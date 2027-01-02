import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest'
import { request } from './session'
import { fresh, topicNote, useFakeServer, writes } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

type Server = ReturnType<typeof useFakeServer>

/** 依文字或名稱按下按鈕，也涵蓋掛在應用程式之外的對話框。 */
async function press(name: string) {
  [...document.querySelectorAll('button')].find((button) => button.textContent!.trim() === name || button.getAttribute('aria-label') === name)!.click()
  await settle()
}

/** 按下搜尋鈕。按鈕另外顯示快捷鍵，不能只比對文字。 */
async function openSearch() {
  document.querySelector<HTMLElement>('button[aria-keyshortcuts]')!.click()
  await settle()
}

/** 從目前焦點送出按鍵。 */
async function key(name: string, more: KeyboardEventInit = {}, target: Element = document.activeElement!) {
  const event = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true, ...more })
  target.dispatchEvent(event)
  await settle()
  return event
}

/** 延後指定路徑的回應，傳回放行的方法。 */
function holdBack(server: Server, path: string) {
  let release = () => {}
  server.holdPath = path
  server.hold = new Promise((resolve) => { release = resolve })
  return async () => {
    release()
    server.hold = undefined
    await settle()
  }
}

/** 開啟中的選單或搜尋。 */
const dialog = () => document.querySelector<HTMLElement>('[role=dialog]')
/** 搜尋輸入欄。 */
const field = () => document.querySelector<HTMLInputElement>('[role=combobox]')!
/** 列出的結果，依畫面順序。 */
const options = () => [...document.querySelectorAll('[role=option]')].map((option) => option.textContent!.trim())
/** 目前選取的結果。 */
const selected = () => document.querySelector('[role=option][aria-selected=true]')?.textContent?.trim()

/** 在搜尋欄輸入。 */
async function type(text: string) {
  field().value = text
  field().dispatchEvent(new Event('input', { bubbles: true }))
  await settle()
}

/** 讀取次數。 */
const count = (server: Server, call: string) => server.calls.filter((item) => item === call).length
/** 目前頁面列出的名稱。 */
const names = (app: VueWrapper) => app.findAll('main [data-name]').map((row) => row.attributes('data-name'))

describe('搜尋', () => {
  test('以按鈕或快捷鍵開啟，每次只讀一次，輸入不再查詢', async () => {
    const server = useFakeServer({ authenticated: true })
    await open('/settings')
    await openSearch()
    expect(document.activeElement).toBe(field())
    expect(options()).toEqual(['總覽', '帳號', '主題與規則', 'Token', '通知模板', '通知範例', '權限檢查', '測試通知', 'Webhook 轉送', '操作紀錄', '設定', 'boss', 'nas', 'ups', 'todo'])
    await type(' NA ')
    expect(options()).toEqual(['nas'])
    await type('token')
    expect(options()).toEqual(['Token'])
    await type('沒有這個')
    expect(dialog()!.textContent).toContain('沒有符合的項目')
    expect([count(server, 'GET /api/users'), count(server, 'GET /api/topics')]).toEqual([1, 1])

    await key('Escape')
    expect(dialog()).toBeNull()
    expect(document.activeElement?.textContent).toContain('搜尋')
    for (const modifier of [{ ctrlKey: true }, { metaKey: true }]) {
      expect((await key('k', modifier)).defaultPrevented).toBe(true)
      expect(field().value).toBe('')
      await key('Escape')
    }
    expect([count(server, 'GET /api/users'), count(server, 'GET /api/topics')]).toEqual([3, 3])
  })

  test('正在輸入、組字或已有對話框時快捷鍵不搶焦點', async () => {
    useFakeServer({ authenticated: true })
    const { app } = await open('/topics')
    for (const target of ['#topic-query', '#filter-environment', '#topic-tags']) {
      // 多行欄位只在登錄表單裡。
      if (target === '#topic-tags') await press('登錄主題')
      const element = app.get<HTMLElement>(target).element
      element.focus()
      expect((await key('k', { ctrlKey: true })).defaultPrevented).toBe(false)
      expect(document.activeElement).toBe(element)
    }
    await press('取消')
    app.get<HTMLElement>('h1').element.focus()
    await key('k', { ctrlKey: true, isComposing: true })
    await key('k')
    await key('k', { ctrlKey: true, shiftKey: true })
    expect(dialog()).toBeNull()
    await press('選單')
    await key('k', { ctrlKey: true })
    expect(document.querySelectorAll('[role=dialog]')).toHaveLength(1)
    expect(document.querySelector('[role=combobox]')).toBeNull()
  })

  test('組字期間的 Enter、方向鍵與 Esc 交給輸入法', async () => {
    useFakeServer({ authenticated: true })
    const { router } = await open('/')
    await openSearch()
    await key('ArrowDown', { isComposing: true })
    expect(selected()).toBe('總覽')
    await key('Enter', { isComposing: true })
    await key('Enter', { keyCode: 229 })
    await key('Escape', { isComposing: true })
    expect(dialog()).not.toBeNull()
    expect(router.currentRoute.value.path).toBe('/')
  })

  test('方向鍵循環選取，Enter 只導覽', async () => {
    const server = useFakeServer({ authenticated: true })
    const { router } = await open('/')
    await openSearch()
    expect(selected()).toBe('總覽')
    await key('ArrowUp')
    expect(selected()).toBe('todo')
    await key('ArrowDown')
    await key('ArrowDown')
    expect(selected()).toBe('帳號')
    expect(document.getElementById(field().getAttribute('aria-activedescendant')!)?.textContent?.trim()).toBe('帳號')
    await type('操作')
    expect(selected()).toBe('操作紀錄')
    await key('Enter')
    expect(dialog()).toBeNull()
    expect(router.currentRoute.value.fullPath).toBe('/audit')
    expect(document.activeElement?.textContent).toBe('操作紀錄')
    expect(server.calls.filter((call) => !call.startsWith('GET '))).toEqual([])
  })

  test('每組只列前十筆並說明符合數', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/topics'] = Array.from({ length: 12 }, (_, index) => topicNote(`lab-${index}`, '測試'))
    await open('/')
    await openSearch()
    await type('lab-')
    expect(options()).toHaveLength(10)
    expect(dialog()!.textContent).toContain('符合 12 個，只列出前 10 個')
  })

  test.each([
    ['/api/users', '帳號', ['todo']], ['/api/topics', '已登錄的主題', ['boss', 'nas', 'ups']],
  ] as const)('只有 %s 失敗時仍可搜尋頁面與另一個來源', async (path, label, rest) => {
    const server = useFakeServer({ authenticated: true })
    server.failPath = path
    await open('/')
    await openSearch()
    expect(options().slice(11)).toEqual(rest)
    expect(dialog()!.textContent).toMatch(new RegExp(`${label}無法取得.*504`))
    await type('設定')
    expect(options()).toEqual(['設定'])
  })

  test('ntfy 離線時說明帳號無法取得，不把舊資料當成現況', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/users'] = { ...server.content['/api/users'], state: 'unreachable', reason: '無法連線到 ntfy。' }
    await open('/')
    await openSearch()
    expect(options().slice(11)).toEqual(['todo'])
    expect(dialog()!.textContent).toContain('帳號無法取得：無法連線到 ntfy。')
  })

  test('慢回應到達後補上，不打斷輸入與目前的選取', async () => {
    const server = useFakeServer({ authenticated: true })
    const release = holdBack(server, '/api/users')
    await open('/')
    await openSearch()
    expect(dialog()!.textContent).toContain('正在讀取帳號')
    await type('o')
    await key('ArrowDown')
    await key('ArrowDown')
    expect(selected()).toBe('todo')
    await release()
    expect(options()).toEqual(['Token', 'Webhook 轉送', 'boss', 'todo'])
    expect(selected()).toBe('todo')
    expect(field().value).toBe('o')
  })

  test('關閉或登入失效後，晚到的回應不再顯示', async () => {
    const server = useFakeServer({ authenticated: true })
    const release = holdBack(server, '/api/users')
    const { router } = await open('/')
    await openSearch()
    await type('nas')
    await key('Escape')
    await release()
    expect(document.body.textContent).not.toContain('符合')

    const again = holdBack(server, '/api/users')
    await openSearch()
    await type('nas')
    server.authenticated = false
    await request('GET', '/api/status').catch(() => {})
    await settle()
    expect(dialog()).toBeNull()
    await again()
    expect(router.currentRoute.value.name).toBe('login')
    expect(document.body.textContent).not.toMatch(/nas|todo/)
  })
})

describe('搜尋選取', () => {
  /** 開啟搜尋並選擇唯一符合的項目。 */
  async function pick(text: string, name = text) {
    await openSearch()
    await type(text)
    ;[...document.querySelectorAll<HTMLElement>('[role=option]')].find((option) => option.textContent!.trim() === name)!.click()
    await settle()
  }

  test('返回主題保留環境與服務，搜尋指定其他主題時清除衝突', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/topics'] = [topicNote('foo', '甲', { environment: 'prod', serviceName: 'mail' }), topicNote('bar', '乙')]
    const { app, router } = await open('/topics')
    await app.get('#filter-environment').setValue('prod')
    await app.get('#filter-serviceName').setValue('mail')
    await router.push('/accounts')
    await router.push('/topics')
    await settle()
    expect(names(app)).toEqual(['foo'])
    await pick('bar')
    expect(names(app)).toEqual(['bar', 'foo'])
    expect((document.activeElement as HTMLElement).dataset.name).toBe('bar')
  })

  test('定位到大小寫完全相同的主題，名稱不進網址、瀏覽紀錄或儲存空間', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/topics'] = [topicNote('todo', '小寫'), topicNote('Todo', '大寫')]
    const { app, router } = await open('/')
    await pick('todo', 'Todo')
    expect(router.currentRoute.value.fullPath).toBe('/topics')
    expect((document.activeElement as HTMLElement).dataset.name).toBe('Todo')
    expect(names(app)).toEqual(['todo', 'Todo'])
    expect(JSON.stringify([{ ...localStorage }, { ...sessionStorage }, history.state, router.options.history.state])).not.toMatch(/todo/i)
  })

  test('目前就在同一頁時重新查詢、清除衝突的條件並展開該帳號', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/accounts')
    await app.get('#account-query').setValue('boss')
    await app.get('#account-role').setValue('admin')
    server.content['/api/users'] = fresh([...server.content['/api/users'].lastValue!, { username: 'new-one', role: 'user', provisioned: false, version: 'new-1' }])
    await pick('new-one')
    expect(count(server, 'GET /api/accounts')).toBe(2)
    expect(app.get<HTMLInputElement>('#account-query').element.value).toBe('')
    expect((document.activeElement as HTMLElement).dataset.name).toBe('new-one')
    expect(document.activeElement!.closest('details')!.open).toBe(true)
  })

  test('選取後項目已移除時說明變動，不套用到其他項目', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/')
    await openSearch()
    await type('ups')
    server.content['/api/users'] = fresh(server.content['/api/users'].lastValue!.filter((user) => user.username !== 'ups'))
    await key('Enter')
    expect(app.get('main').text()).toContain('「ups」已不在清單中')
    expect(document.activeElement?.tagName).toBe('H1')
    expect(app.findAll('details[open]')).toHaveLength(0)
  })

  test('目標頁讀取失敗時不宣稱項目已移除', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/')
    await openSearch()
    await type('ups')
    server.failPath = '/api/accounts'
    await key('Enter')
    expect(app.get('main').text()).toContain('無法確認「ups」是否還在')
    server.failPath = ''
    await press('重新整理')
    expect(app.get('main').text()).not.toContain('無法確認')
    expect(app.get('main').text()).not.toContain('已不在清單中')
  })
})

describe('Token 與操作紀錄的條件', () => {
  /** 從側欄前往頁面。 */
  async function visit(app: VueWrapper, label: string) {
    await app.findAll('header nav a').find((link) => link.text() === label)!.trigger('click')
    await settle()
  }
  /** 一筆成功的操作紀錄。 */
  const audit = (id: number, trackingId: string) => ({
    id, action: 'users.create', username: 'ups', actor: 'admin', outcome: 'succeeded', startedAt: '2026-12-25T06:03:00Z', trackingId, received: null, unresolved: false,
  })

  test('從側欄或搜尋回到 Token 頁時保留期限，首頁的 30 天入口優先', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app, router } = await open('/tokens?days=7')
    await visit(app, '總覽')
    await visit(app, 'Token')
    expect(router.currentRoute.value.fullPath).toBe('/tokens?days=7')
    await visit(app, '總覽')
    await openSearch()
    await type('token')
    await key('Enter')
    expect(router.currentRoute.value.fullPath).toBe('/tokens?days=7')

    await visit(app, '總覽')
    await app.get('#expiring-tokens a').trigger('click')
    await settle()
    expect(router.currentRoute.value.fullPath).toBe('/tokens?days=30')
    await visit(app, '總覽')
    await visit(app, 'Token')
    expect(router.currentRoute.value.fullPath).toBe('/tokens?days=30')
    // 全部也是明確的選擇，之後不會又變回 30 天。
    await app.findAll('nav[aria-label="到期篩選"] a')[0]!.trigger('click')
    await settle()
    await visit(app, '總覽')
    await visit(app, 'Token')
    expect(router.currentRoute.value.fullPath).toBe('/tokens')
    // 每次進入都重新查詢，不沿用上次的結果。
    expect(count(server, 'GET /api/tokens')).toBe(6)
  })

  test('部分帳號沒有查到時，不提供排序，數量也不稱為全部', async () => {
    const server = useFakeServer({ authenticated: true })
    const { items, ...rest } = server.content['/api/tokens']
    server.content['/api/tokens'] = { ...rest, state: 'partial', checkedAccounts: 1, items: items.slice(1), failures: [{ username: 'nas', state: 'timeout', reason: 'ntfy 逾時未回應。', manual: null }] }
    const { app } = await open('/tokens?days=30')
    const filters = app.get('nav[aria-label="到期篩選"]').text().replace(/\s+/g, ' ')
    expect(filters).toContain('已查到的 3')
    expect(filters).not.toContain('全部')
    expect(app.get('main').text()).not.toContain('排序')
  })

  test('操作紀錄保留條件並從第一頁重新讀取，明確的追蹤碼連結優先', async () => {
    const server = useFakeServer({ authenticated: true })
    Object.assign(server.content, {
      '/api/audit?unresolved=false&account=ups': { entries: [audit(9, 'NEW')], next: 5, retentionDays: 90 },
      '/api/audit?unresolved=false&account=ups&before=5': { entries: [audit(4, 'OLD')], next: null, retentionDays: 90 },
    })
    const { app, router } = await open('/audit?account=ups')
    await press('顯示更早的紀錄')
    expect(app.get('main').text()).toContain('OLD')
    await visit(app, '設定')
    await visit(app, '操作紀錄')
    expect(router.currentRoute.value.fullPath).toBe('/audit?account=ups')
    expect(app.get('main').text()).toContain('NEW')
    expect(app.get('main').text()).not.toContain('OLD')

    await visit(app, '總覽')
    await app.get('#local-summary a[href="/audit?unresolved=true"]').trigger('click')
    await settle()
    expect(router.currentRoute.value.fullPath).toBe('/audit?unresolved=true')
  })

  test.each(['主動登出', '工作階段失效', '改密'])('%s後重新登入，所有條件回到預設', async (reason) => {
    const server = useFakeServer({ authenticated: true })
    const { app, router } = await open('/tokens?days=7')
    await visit(app, '帳號')
    await app.get('#account-query').setValue('ups')
    await app.get('#account-order').setValue('descending')
    if (reason === '主動登出') await press('登出')
    else if (reason === '工作階段失效') {
      await visit(app, '總覽')
      server.authenticated = false
      await request('GET', '/api/status').catch(() => {})
    } else {
      server.reply = () => new Response(null, { status: 204 })
      await visit(app, '設定')
      for (const [id, value] of [['current', 'right password'], ['new', 'another password'], ['confirm', 'another password']]) await app.get(`#${id}`).setValue(value)
      await app.get('form').trigger('submit')
    }
    await settle()
    expect(router.currentRoute.value.name).toBe('login')
    await app.get('input[type=password]').setValue('right password')
    await app.get('form').trigger('submit')
    await settle()

    expect(app.findAll('header nav a').map((link) => link.attributes('href'))).toContain('/tokens')
    await visit(app, '帳號')
    expect(app.get<HTMLInputElement>('#account-query').element.value).toBe('')
    expect(names(app)).toEqual(['boss', 'nas', 'ups'])
  })
})

describe('複製', () => {
  const copied = vi.fn<(text: string) => Promise<void>>()
  beforeEach(() => {
    copied.mockReset().mockResolvedValue()
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: copied } })
  })
  afterEach(() => { Reflect.deleteProperty(navigator, 'clipboard') })

  test('帳號、主題與追蹤碼各有說明對象的複製按鈕', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/audit?unresolved=false'].entries = [{
      id: 9, action: 'users.create', username: 'ups', actor: 'admin', outcome: 'succeeded', startedAt: '2026-12-25T06:03:00Z', trackingId: 'ABC123', received: null, unresolved: false,
    }]
    const { router } = await open('/accounts')
    for (const [path, name, text] of [['/accounts', '複製帳號 ups', 'ups'], ['/topics', '複製主題 todo', 'todo'], ['/audit', '複製追蹤碼 ABC123', 'ABC123']] as const) {
      await router.push(path)
      await settle()
      await press(name)
      expect(copied).toHaveBeenLastCalledWith(text)
      expect(document.querySelector('[data-copy] [role=status]:not(:empty)')!.textContent).toBe('已複製')
    }
  })

  test.each(['拒絕', '沒有剪貼簿功能'])('瀏覽器%s時提供可手選的文字，不宣稱成功', async (reason) => {
    if (reason === '拒絕') copied.mockRejectedValue(new DOMException('denied', 'NotAllowedError'))
    else Reflect.deleteProperty(navigator, 'clipboard')
    useFakeServer({ authenticated: true })
    const { app } = await open('/topics')
    await press('複製主題 todo')
    const status = app.get('[data-copy] [role=status]')
    expect(status.text()).toMatch(/不允許複製.*手動選取/)
    expect(status.get('.select-all').text()).toBe('todo')
    expect(app.text()).not.toContain('已複製')
  })

  test('結果未知時保留追蹤碼與複製，不提供重做', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/capabilities'] = writes
    server.reply = () => Response.json({ outcome: 'unknown', trackingId: 'LOST99', message: '沒有收到 ntfy 的回應。', auditSaved: true, secret: null })
    const { app } = await open('/accounts')
    await press('刪除帳號：ups')
    await app.get('#change-confirmation').setValue('ups')
    await app.get('dialog form').trigger('submit')
    await settle()
    expect(document.activeElement?.textContent).toMatch(/結果未知.*核對前不要重做.*LOST99/)
    await press('複製追蹤碼 LOST99')
    expect(copied).toHaveBeenLastCalledWith('LOST99')
  })
})

describe('時間與更新狀態', () => {
  beforeEach(() => { vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'], now: new Date('2026-12-25T09:03:30Z') }) })
  afterEach(() => { vi.useRealTimers() })
  /** 標題列的完整文字。 */
  const headline = (app: VueWrapper) => app.get('main h1').element.parentElement!.textContent!.replace(/\s+/g, ' ')

  test('預設顯示含時區的完整時間，可改看相對時間並跨頁沿用', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app, router } = await open('/accounts')
    expect(headline(app)).toMatch(/資料時間 2026\/12\/25 14:03:00 \[?GMT\+8/)
    await press('改看相對時間')
    expect(headline(app)).toContain('資料時間 3 小時前')
    expect(document.activeElement?.textContent).toContain('改看完整時間')

    server.content['/api/status'].observedAt = '2026-12-25T09:01:00Z'
    await router.push('/')
    await settle()
    expect(app.get('#ntfy-status').text()).toContain('查詢時間 2 分鐘前')
    // 時間隨本機時鐘前進，不向後台查詢。
    const calls = server.calls.length
    vi.advanceTimersByTime(60_000)
    await settle()
    expect(app.get('#ntfy-status').text()).toContain('查詢時間 3 分鐘前')
    expect(server.calls).toHaveLength(calls)
    await press('改看完整時間')
    expect(app.get('#ntfy-status').text()).toMatch(/2026\/12\/25\s17:01:00/)
  })

  test.each([
    ['2026-12-25T09:03:10Z', '不到 1 分鐘前'], ['2026-12-25T08:04:30Z', '59 分鐘前'], ['2026-12-24T09:03:31Z', '23 小時前'], ['2026-12-20T09:03:30Z', '5 天前'],
    // 本機時鐘較慢時不顯示成負數，直接列出完整時間。
    ['2026-12-25T09:10:00Z', /2026\/12\/25\s17:10:00/],
  ])('相對時間 %s', async (time, expected) => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/users'].lastSuccessAt = time
    const { app } = await open('/accounts')
    await press('改看相對時間')
    expect(headline(app)).toMatch(expected)
  })

  test('更新失敗時標示舊資料的時間，不宣稱成功，可再次更新', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/audit')
    const status = () => app.get('main h1 ~ p [role=status]').text()
    expect(status()).toBe('後台已回應')
    expect(headline(app)).toMatch(/讀取時間 2026\/12\/25\s17:03:30/)

    vi.setSystemTime('2026-12-25T10:00:00Z')
    server.failPath = '/api/audit?unresolved=false'
    await press('重新整理')
    expect(app.get('[role=alert]').text()).toMatch(/504.*以下是上次讀到的內容/)
    expect(headline(app)).toMatch(/讀取時間 2026\/12\/25\s17:03:30/)
    expect(status()).toBe('')

    server.failPath = ''
    const release = holdBack(server, '/api/audit?unresolved=false')
    await press('重新整理')
    expect(status()).toBe('正在讀取…')
    await release()
    expect(status()).toBe('後台已回應')
    expect(headline(app)).toMatch(/讀取時間 2026\/12\/25\s18:00:00/)
  })

  test('主題登錄更新失敗時標明是何時讀到的', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/topics')
    server.failPath = '/api/topics'
    await press('重新整理')
    expect(app.get('#topic-count').text()).toMatch(/登錄數無法取得，以下是 2026\/12\/25\s17:03:30 .*讀到的內容/)
  })
})

describe('未送出的編輯', () => {
  /** 正在顯示的捨棄確認。 */
  const asking = () => [...document.querySelectorAll('dialog[open]')].find((item) => item.textContent!.includes('捨棄表單裡的修改'))
  /** 各頁可以編輯的表單：開啟後修改一欄。 */
  const forms = [
    { name: '新主題', path: '/topics', field: '#topic-description', edit: () => press('登錄主題') },
    { name: '修改主題', path: '/topics', field: '#topic-description', edit: () => press('編輯 todo') },
    { name: 'Token 備註', path: '/tokens', field: '#token-note', edit: () => press('編輯備註：ups nas-backup tk_…wxyz') },
    { name: '建立帳號', path: '/accounts', field: '#change-username', edit: () => press('建立帳號') },
    { name: '設定規則', path: '/accounts', field: '#change-topic', edit: () => press('為 ups 新增規則') },
    { name: '建立 Token', path: '/accounts/ups/tokens', field: '#token-label', edit: () => press('建立 Token') },
    { name: '更換密碼', path: '/settings', field: '#new', edit: async () => {} },
  ]
  /** 開啟表單並輸入內容，模擬使用者停在該欄。 */
  async function draft({ path, field, edit }: typeof forms[number]) {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/capabilities'] = writes
    const opened = await open(path)
    await edit()
    const input = opened.app.get<HTMLInputElement>(field)
    input.element.focus()
    await input.setValue('draft-value')
    return { server, ...opened, input, saved: () => server.calls.filter((call) => !call.startsWith('GET ')) }
  }

  test.each(forms)('$name：取消離開時保留輸入與焦點，捨棄後離開，都沒有寫入', async (form) => {
    const { router, input, saved } = await draft(form)
    const leaving = router.push('/permissions')
    await settle()
    expect(asking()).toBeDefined()
    expect(document.activeElement?.textContent).toBe('繼續編輯')
    await press('繼續編輯')
    await leaving
    expect(router.currentRoute.value.path).toBe(form.path)
    expect(input.element.value).toBe('draft-value')
    expect(document.activeElement).toBe(input.element)

    void router.push('/permissions')
    await settle()
    await press('捨棄修改')
    expect(router.currentRoute.value.path).toBe('/permissions')
    expect(asking()).toBeUndefined()
    expect(document.body.innerHTML + JSON.stringify([{ ...localStorage }, { ...sessionStorage }])).not.toContain('draft-value')
    expect(saved()).toEqual([])
  })

  test.each(forms)('$name：沒有修改時直接離開', async ({ path, edit }) => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/capabilities'] = writes
    const { router } = await open(path)
    await edit()
    await router.push('/permissions')
    expect(router.currentRoute.value.path).toBe('/permissions')
  })

  test.each(forms)('$name：工作階段失效時立即回到登入頁，不詢問也不留下內容', async (form) => {
    const { server, router } = await draft(form)
    const leaving = router.push('/permissions')
    await settle()
    expect(asking()).toBeDefined()
    server.authenticated = false
    await request('GET', '/api/status').catch(() => {})
    await leaving
    await settle()
    expect(router.currentRoute.value.name).toBe('login')
    expect(document.querySelector('dialog')).toBeNull()
    expect(document.body.innerHTML).not.toContain('draft-value')
  })

  test('登出不受未送出的編輯阻擋', async () => {
    const { router } = await draft(forms[2]!)
    await press('登出')
    expect(router.currentRoute.value.fullPath).toBe('/login')
  })

  test('關閉表單前同樣確認，按 Esc 也不會直接關閉', async () => {
    const { app, input } = await draft(forms[3]!)
    await press('取消')
    expect(asking()).toBeDefined()
    await press('繼續編輯')
    expect(input.element.value).toBe('draft-value')
    expect(document.activeElement).toBe(input.element)

    const cancel = new Event('cancel', { cancelable: true })
    app.get('dialog').element.dispatchEvent(cancel)
    await settle()
    expect(cancel.defaultPrevented).toBe(true)
    await press('繼續編輯')
    // 連按 Esc 時瀏覽器會強制關閉，要重新開啟並詢問。
    app.get<HTMLDialogElement>('dialog').element.close()
    await settle()
    expect(app.get<HTMLDialogElement>('dialog').element.open).toBe(true)
    await press('捨棄修改')
    expect(document.querySelector('dialog')).toBeNull()
  })

  test('確認視窗的 close 事件晚到時，選擇立即生效，也不影響下一次詢問', async () => {
    const { input } = await draft(forms[3]!)
    // 瀏覽器在關閉後才送出 close 事件，中間可能已經有其他操作。
    const late: (() => void)[] = []
    HTMLDialogElement.prototype.close = function () {
      this.open = false
      late.push(() => this.dispatchEvent(new Event('close')))
    }
    await press('取消')
    await press('繼續編輯')
    expect(asking()).toBeUndefined()
    expect(document.activeElement).toBe(input.element)

    await press('取消')
    late.splice(0).forEach((send) => send())
    await settle()
    expect(asking()).toBeDefined()
    expect(document.activeElement?.textContent).toBe('繼續編輯')

    await press('捨棄修改')
    expect(asking()).toBeUndefined()
    late.splice(0).forEach((send) => send())
    await settle()
    expect(document.querySelector('dialog')).toBeNull()
  })

  test('送出中離開不攔截，也不重送', async () => {
    const { server, app, router, saved } = await draft(forms[1]!)
    const release = holdBack(server, '/api/topics/todo')
    await app.get('dialog form').trigger('submit')
    await router.push('/permissions')
    expect(asking()).toBeUndefined()
    expect(router.currentRoute.value.path).toBe('/permissions')
    await release()
    expect(saved()).toEqual(['PUT /api/topics/todo'])
  })

  test('對話框送出中離開也不攔截', async () => {
    const { server, app, router, saved } = await draft(forms[4]!)
    await app.get('input[value=read-only]').setValue()
    const release = holdBack(server, '/api/acl')
    await app.get('dialog form').trigger('submit')
    await router.push('/permissions')
    expect(router.currentRoute.value.path).toBe('/permissions')
    await release()
    expect(saved()).toEqual(['PUT /api/acl'])
  })

  test('只由密碼管理員帶入現用密碼時不算修改', async () => {
    useFakeServer({ authenticated: true })
    const { app, router } = await open('/settings')
    await app.get('#current').setValue('autofilled')
    await router.push('/')
    expect(router.currentRoute.value.path).toBe('/')
  })

  test('明文還沒保存時仍留在原頁，工作階段失效則優先離開並丟棄', async () => {
    const { server, app, router } = await draft(forms[5]!)
    server.reply = () => Response.json({ outcome: 'succeeded', trackingId: 'ABC123', message: '完成', auditSaved: true, secret: 'tk_only_shown_once' })
    await app.get('input[value=never]').setValue()
    await app.get('dialog form').trigger('submit')
    await settle()
    await router.push('/permissions')
    expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
    expect(app.text()).toContain('tk_only_shown_once')

    server.authenticated = false
    await request('GET', '/api/status').catch(() => {})
    await settle()
    expect(router.currentRoute.value.name).toBe('login')
    expect(document.body.innerHTML).not.toContain('tk_only_shown_once')
  })

  test('從搜尋前往其他清單卻保留編輯時，之後不會突然定位', async () => {
    const { router } = await draft(forms[2]!)
    await openSearch()
    await type('ups')
    await key('Enter')
    await press('繼續編輯')
    expect(router.currentRoute.value.path).toBe('/tokens')
    void router.push('/accounts')
    await settle()
    await press('捨棄修改')
    expect(document.activeElement?.tagName).toBe('H1')
  })

  test('從搜尋前往其他清單並捨棄編輯後，仍會移到選取的項目', async () => {
    await draft(forms[2]!)
    await openSearch()
    await type('ups')
    await key('Enter')
    await press('捨棄修改')
    expect((document.activeElement as HTMLElement).dataset.name).toBe('ups')
  })

  test('詢問時又前往另一頁，以最後的目的地為準，只詢問一次', async () => {
    const { router } = await draft(forms[2]!)
    void router.push('/accounts')
    await settle()
    void router.push('/settings')
    await settle()
    expect(document.querySelectorAll('dialog[open]')).toHaveLength(1)
    await press('捨棄修改')
    expect(router.currentRoute.value.path).toBe('/settings')
    expect(asking()).toBeUndefined()
  })

  test('出現確認或換頁時關閉搜尋', async () => {
    const { router } = await draft(forms[2]!)
    await openSearch()
    void router.push('/permissions')
    await settle()
    expect(asking()).toBeDefined()
    expect(dialog()).toBeNull()
    await press('捨棄修改')
    await openSearch()
    await router.push('/')
    await settle()
    expect(dialog()).toBeNull()
  })

  test('移除途中不開啟表單，也不重複送出，完成後才能編輯下一筆', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/topics'] = [topicNote('nas', '硬碟'), topicNote('todo', '待辦提醒')]
    const { app } = await open('/topics')
    const release = holdBack(server, '/api/topics/todo')
    await press('移除 todo')
    await press('移除 todo')
    for (const name of ['編輯 nas', '登錄主題']) {
      await press(name)
      expect(app.find('dialog').exists()).toBe(false)
    }
    await release()
    expect(count(server, 'DELETE /api/topics/todo')).toBe(1)
    await press('編輯 nas')
    expect(app.get('dialog h2').text()).toBe('編輯「nas」')
  })

  test('完成訊息在清單更新後才出現，看到訊息時就能接著操作下一筆', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/topics'] = [topicNote('nas', '硬碟'), topicNote('todo', '待辦提醒')]
    const { app } = await open('/topics')
    const release = holdBack(server, '/api/topics')
    await press('移除 todo')
    expect(server.content['/api/topics']).toHaveLength(1)
    expect(app.text()).not.toContain('已移除「todo」')
    await release()
    expect(app.text()).toContain('已移除「todo」')
    await press('移除 nas')
    expect(server.content['/api/topics']).toEqual([])
  })

  test('捨棄備註後重新盤點只取得其他帳號，原項目再出現也不恢復草稿', async () => {
    const { server, app, saved } = await draft(forms[2]!)
    const original = server.content['/api/tokens']
    server.content['/api/tokens'] = { ...original, state: 'partial', checkedAccounts: 1, items: original.items.slice(0, 1),
      failures: [{ username: 'ups', state: 'timeout', reason: '逾時', manual: null }] }
    await press('重新整理')
    await press('捨棄修改')
    expect(app.text()).toContain('只查到')
    server.content['/api/tokens'] = original
    await press('重新整理')
    expect(app.find('#token-note').exists()).toBe(false)
    await forms[2]!.edit()
    expect(app.get<HTMLInputElement>('#token-note').element.value).not.toBe('draft-value')
    expect(saved()).toEqual([])
  })

  test('編輯備註時切換到期篩選，先確認再收起表單', async () => {
    const { app, router, input } = await draft(forms[2]!)
    void router.push('/tokens?days=7')
    await settle()
    await press('繼續編輯')
    expect(input.element.value).toBe('draft-value')
    void router.push('/tokens?days=7')
    await settle()
    await press('捨棄修改')
    expect(router.currentRoute.value.fullPath).toBe('/tokens?days=7')
    expect(app.find('#token-note').exists()).toBe(false)
    await router.push('/permissions')
    expect(router.currentRoute.value.path).toBe('/permissions')
  })

  test('儲存備註途中切換到期篩選，失敗後回來仍看得到原因與輸入', async () => {
    const { server, app, router } = await draft(forms[2]!)
    server.rejectNote = () => new Response(null, { status: 503 })
    const release = holdBack(server, '/api/users/ups/tokens/aa11/note')
    await app.get('main form').trigger('submit')
    await router.push('/tokens?days=7')
    await release()
    await router.push('/tokens')
    await settle()
    expect(app.get<HTMLInputElement>('#token-note').element.value).toBe('draft-value')
    expect(app.find('main form [role=alert]').exists()).toBe(true)
  })

  test('明文還沒保存時，直接換到另一個帳號也會留在原頁', async () => {
    const { server, app, router } = await draft(forms[5]!)
    server.reply = () => Response.json({ outcome: 'succeeded', trackingId: 'ABC123', message: '完成', auditSaved: true, secret: 'tk_only_shown_once' })
    await app.get('input[value=never]').setValue()
    await app.get('dialog form').trigger('submit')
    await settle()
    await router.push('/accounts/nas/tokens')
    expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
    expect(app.text()).toContain('tk_only_shown_once')
  })
})
