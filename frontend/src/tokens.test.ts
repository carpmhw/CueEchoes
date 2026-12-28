import { enableAutoUnmount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

const path = '/api/users/ups/tokens'
const secret = 'tk_abcdefghijklmnopqrstuvwxyz012'

beforeEach(resetApp)
enableAutoUnmount(afterEach)

/** 登入並開啟 ups 的 Token 頁。 */
async function openTokens() {
  const server = useFakeServer({ authenticated: true })
  return { server, ...await open('/accounts/ups/tokens') }
}

/** 依文字或名稱按下按鈕；對話框開啟時只在其中尋找。 */
async function press(app: VueWrapper, name: string) {
  const scope = app.find('dialog').exists() ? app.get('dialog') : app
  await scope.findAll('button').find((button) => button.text() === name || button.attributes('aria-label') === name)!.trigger('click')
  await settle()
}

/** 送出目前的表單。 */
async function submit(app: VueWrapper) {
  await app.get('dialog form').trigger('submit')
  await settle()
}

/** 填妥並送出不到期的 Token，後台回傳明文。 */
async function create(app: VueWrapper, server: ReturnType<typeof useFakeServer>, outcome = 'succeeded') {
  server.reply = () => Response.json({ outcome, trackingId: 'ABC123', message: '後台的說明。', auditSaved: true, secret })
  await press(app, '建立 Token')
  await app.get('#token-label').setValue('grafana')
  await app.get('input[value=never]').setValue()
  await submit(app)
}

test('備註儲存期間唯讀且不重送或重新盤點', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/tokens')
  await press(app, '編輯備註：ups nas-backup tk_…wxyz')
  const input = app.get<HTMLInputElement>('#token-note')
  await input.setValue(' A ')
  let release = () => {}
  server.hold = new Promise(resolve => { release = resolve })
  server.holdPath = `${path}/aa11/note`
  const form = app.get('[data-token] form')
  await form.trigger('submit')
  expect(input.element.readOnly).toBe(true)
  await form.trigger('submit')
  await press(app, '重新整理')
  expect(server.calls.filter(call => call === 'GET /api/tokens')).toHaveLength(1)
  release()
  await settle()
  expect(server.changes).toHaveLength(1)
  expect(app.text()).toContain('備註：A')
  await press(app, '重新整理')
  expect(app.text()).toContain('備註：A')
})

test('從帳號頁進入，管理員帳號沒有入口', async () => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open('/accounts')
  const links = app.findAll('main li a')
  expect(links.map((link) => link.text())).toEqual(['查看 nas 的 Token', '查看 ups 的 Token'])

  await links[1]!.trigger('click')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
  expect(document.activeElement?.textContent).toBe('「ups」的 Token')
})

test('清單顯示遮罩、到期與最近使用，並列出停用的操作與人工步驟', async () => {
  const { app } = await openTokens()
  const rows = app.findAll('main ul li').map((row) => row.text().replace(/\s+/g, ' '))

  expect(rows[0]).toMatch(/nas-backup ?tk_…wxyz ?不到期 ?最近使用：2026\/12\/24 09:00/)
  expect(rows[1]).toMatch(/沒有填寫用途 ?tk_…1234 ?2027\/3\/1 08:00 到期 ?最近使用：沒有紀錄/)
  expect(app.get('section').text()).toContain('上游沒有提供。')
  expect(app.get('section').text()).toContain('ntfy token remove')
})

test('已經到期的 Token 會標明', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content[path].tokens.lastValue![1]!.expiresAt = '2020-01-01T00:00:00Z'
  const { app } = await open('/accounts/ups/tokens')

  expect(app.findAll('main ul li')[1]!.text()).toMatch(/已在 2020\/1\/1\s08:00 到期/)
})

test('明文只顯示到關閉為止，之後畫面與瀏覽器儲存都找不到', async () => {
  const { app, server } = await openTokens()
  await create(app, server)

  expect(server.changes).toEqual([{ call: `POST ${path}`, body: { label: 'grafana', expiresInDays: null, version: 'ups-1' } }])
  expect(app.get('dialog').text()).toContain(secret)
  expect(document.activeElement?.textContent).toBe('立即保存這枚 Token')
  server.calls = []
  await press(app, '我已保存，關閉')

  expect(app.find('dialog').exists()).toBe(false)
  expect(server.calls).toContain(`GET ${path}`)
  expect(document.activeElement?.textContent).toContain('已完成')
  expect(document.documentElement.outerHTML).not.toContain(secret)
  expect(JSON.stringify([{ ...localStorage }, { ...sessionStorage }, history.state])).not.toContain(secret)
})

test('還沒確認保存時不會被 Esc 關閉', async () => {
  const { app, server } = await openTokens()
  await create(app, server)
  const dialog = app.get('dialog').element as HTMLDialogElement
  const cancel = new Event('cancel', { cancelable: true })
  dialog.dispatchEvent(cancel)
  expect(cancel.defaultPrevented).toBe(true)
  // 瀏覽器強制關閉時重新開啟。
  dialog.close()
  await settle()

  expect(dialog.open).toBe(true)
  expect(dialog.textContent).toContain(secret)
})

test('還沒確認保存時上一頁不會離開', async () => {
  const { app, server, router } = await openTokens()
  await create(app, server)
  await router.push('/accounts')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
  expect(app.get('dialog').text()).toContain(secret)

  await press(app, '我已保存，關閉')
  await router.push('/accounts')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts')
})

test('離開網頁時丟棄明文，上一頁不會還原', async () => {
  const { app, server } = await openTokens()
  await create(app, server)
  window.dispatchEvent(new Event('pagehide'))
  await settle()

  expect(document.documentElement.outerHTML).not.toContain(secret)
  expect(app.find('dialog').exists()).toBe(false)
})

test('已建立但無法確認時仍顯示明文與後台的說明', async () => {
  const { app, server } = await openTokens()
  await create(app, server, 'unknown')

  expect(app.get('dialog').text()).toContain(secret)
  expect(app.get('dialog').text()).toContain('還沒有確認它在清單中')
  await press(app, '我已保存，關閉')
  expect(document.activeElement?.textContent).toContain('結果未知')
})

test('複製成功與被拒絕時都有說明', async () => {
  const { app, server } = await openTokens()
  const writeText = vi.fn(async (_: string) => {})
  vi.stubGlobal('navigator', { clipboard: { writeText } })
  await create(app, server)
  await press(app, '複製 Token')
  expect(writeText).toHaveBeenCalledWith(secret)
  expect(app.get('dialog [role=status]').text()).toContain('已複製')

  writeText.mockRejectedValue(new Error('denied'))
  await press(app, '複製 Token')
  expect(app.get('dialog [role=status]').text()).toContain('手動選取')
})

test('到期方式必須選擇，指定天數時送出數字', async () => {
  const { app, server } = await openTokens()
  await press(app, '建立 Token')
  expect(document.activeElement?.id).toBe('token-label')
  expect((app.get('dialog form').element as HTMLFormElement).checkValidity()).toBe(false)
  await app.get('#token-label').setValue('grafana')
  expect((app.get('dialog form').element as HTMLFormElement).checkValidity()).toBe(false)
  await app.get('input[value=days]').setValue()
  await app.get('#token-days').setValue('3651')
  expect((app.get('dialog form').element as HTMLFormElement).checkValidity()).toBe(false)
  await app.get('#token-days').setValue('30')
  expect(app.get('dialog [role=status]').text()).toMatch(/約在 20.+ 到期/)
  await submit(app)

  expect(server.changes[0]!.body).toEqual({ label: 'grafana', expiresInDays: 30, version: 'ups-1' })
})

test('建立後沒有收到回應時不重送，並說明如何善後', async () => {
  const { app, server } = await openTokens()
  server.reply = () => { throw new TypeError('Failed to fetch') }
  await press(app, '建立 Token')
  await app.get('#token-label').setValue('grafana')
  await app.get('input[value=never]').setValue()
  await submit(app)

  expect(server.changes).toHaveLength(1)
  expect(document.activeElement?.textContent).toContain('結果未知')
  expect(document.activeElement?.textContent).toContain('用途為「grafana」的新 Token，請撤銷後重新建立')
})

test('撤銷前確認帳號與目標，只送出識別碼', async () => {
  const { app, server } = await openTokens()
  await press(app, '撤銷 nas-backup tk_…wxyz')
  const text = app.get('dialog').text().replace(/\s+/g, ' ')
  expect(text).toMatch(/撤銷「ups」的 Token.*nas-backup.*tk_…wxyz/)
  expect(document.activeElement?.textContent).toBe('取消')
  await submit(app)

  expect(server.changes).toEqual([{ call: `DELETE ${path}/aa11`, body: undefined }])
  expect(document.activeElement?.textContent).toContain('已完成')
})

test('設定檔維護的帳號只能查看', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content[path].user!.provisioned = true
  const { app } = await open('/accounts/ups/tokens')

  expect(app.findAll('main button').map((button) => button.text())).toEqual(['重新整理', '改看相對時間'])
  expect(app.get('main').text()).toContain('請修改設定檔')
})

test('上游只有個人端點時沒有按鈕，顯示原因與人工步驟', async () => {
  const server = useFakeServer({ authenticated: true })
  const view = server.content[path]
  view.tokens = { state: 'malformed', reason: 'ntfy 沒有這個端點。', lastValue: null, lastSuccessAt: null }
  view.capabilities = view.capabilities.map((capability) => ({ ...capability, enabled: false, reason: 'ntfy 沒有這個端點。' }))
  const { app } = await open('/accounts/ups/tokens')

  expect(app.findAll('main button').map((button) => button.text())).toEqual(['重新整理'])
  expect(app.get('main').text()).toContain('這不代表清單是空的')
  expect(app.findAll('section > ul > li')).toHaveLength(5)
  expect(app.get('section').text()).toContain('ntfy token add')
})

test('換成另一個帳號時不沿用前一個帳號的資料', async () => {
  const { app, router, server } = await openTokens()
  const empty = { ...server.content[path], tokens: { ...server.content[path].tokens, lastValue: [] } }
  Object.assign(server.content, { '/api/users/nas/tokens': empty })
  await router.push('/accounts/nas/tokens')
  await settle()

  expect(app.get('h1').text()).toBe('「nas」的 Token')
  expect(app.get('main').text()).toContain('這個帳號沒有任何 Token')
})

describe('換發', () => {
  const rotate = '換發 nas-backup tk_…wxyz'
  /** 等待人工驗證的引導，不存在時代表已經結束。 */
  const guide = (app: VueWrapper) => app.find('section[aria-labelledby="rotation-heading"]')
  /** 實際送出的撤銷。 */
  const deletions = (server: ReturnType<typeof useFakeServer>) => server.changes.filter((change) => change.call.startsWith('DELETE'))

  /** 填妥並送出新的 Token，回應可以改壞其中幾項。 */
  async function replace(app: VueWrapper, server: ReturnType<typeof useFakeServer>, result = {}) {
    server.reply = () => Response.json({ outcome: 'succeeded', trackingId: 'ABC123', message: '後台的說明。', auditSaved: true, secret, ...result })
    await press(app, rotate)
    await app.get('#token-label').setValue('nas-backup-2027')
    await app.get('input[value=never]').setValue()
    await submit(app)
  }

  /** 完成建立並保存明文，停在等待人工驗證。 */
  async function reachSwitch() {
    const context = await openTokens()
    await replace(context.app, context.server)
    await press(context.app, '我已保存，關閉')
    context.server.reply = () => Response.json({ outcome: 'succeeded', trackingId: 'DEF456', message: '後台的說明。', auditSaved: true, secret: null })
    return context
  }

  /** 勾選已驗證並繼續，回報是否開啟撤銷確認。 */
  async function verify(app: VueWrapper) {
    await guide(app).get('input[type=checkbox]').setValue(true)
    await guide(app).get('form').trigger('submit')
    await settle()
    return app.find('dialog').exists()
  }

  test('保存、人工驗證並另行確認後，只撤銷原本那一枚一次', async () => {
    const { app, server } = await openTokens()
    await press(app, rotate)
    expect(app.get('dialog').text()).toMatch(/換發.*nas-backup.*tk_…wxyz/s)
    expect((app.get('#token-label').element as HTMLInputElement).value).toBe('')
    await press(app, '取消')
    await replace(app, server)
    expect(app.get('dialog').text()).toContain(secret)
    expect(guide(app).exists()).toBe(false)
    await press(app, '我已保存，關閉')

    const text = guide(app).text()
    expect(text).toContain('tk_…wxyz')
    expect(text).toContain('實際使用')
    expect(text).toContain('「最近使用」時間或後台的測試通知都不能代替')
    expect(document.documentElement.outerHTML).not.toContain(secret)
    server.calls = []
    expect(await verify(app)).toBe(true)
    // 先重新讀取現況，再開啟另一個確認。
    expect(server.calls).toEqual([`GET ${path}`])
    expect(app.get('dialog').text().replace(/\s+/g, ' ')).toMatch(/撤銷「ups」的 Token.*nas-backup.*tk_…wxyz.*無法復原/)
    expect(deletions(server)).toEqual([])
    server.reply = () => Response.json({ outcome: 'succeeded', trackingId: 'DEF456', message: '後台的說明。', auditSaved: true, secret: null })
    await submit(app)

    expect(server.changes).toEqual([
      { call: `POST ${path}`, body: { label: 'nas-backup-2027', expiresInDays: null, version: 'ups-1' } },
      { call: `DELETE ${path}/aa11`, body: undefined },
    ])
    expect(guide(app).exists()).toBe(false)
  })

  test('沒有勾選已驗證時不能繼續', async () => {
    const { app, server } = await reachSwitch()
    expect((guide(app).get('form').element as HTMLFormElement).checkValidity()).toBe(false)
    await guide(app).get('form').trigger('submit')
    await settle()
    expect(app.find('dialog').exists()).toBe(false)
    expect(deletions(server)).toEqual([])
  })

  test.each([
    ['稽核沒有保存', { auditSaved: false }],
    ['結果未知但有明文', { outcome: 'unknown' }],
    ['結果未知且沒有明文', { outcome: 'unknown', secret: null }],
    ['建立失敗', { outcome: 'failed', secret: null }],
  ])('%s時停止引導並提示核對', async (_, result) => {
    const { app, server } = await openTokens()
    await replace(app, server, result)
    if ('secret' in result === false) await press(app, '我已保存，關閉')

    expect(guide(app).exists()).toBe(false)
    expect(app.get('main').text()).toMatch(/換發已停止，舊的 Token 沒有撤銷。.*核對/)
    expect(server.changes).toHaveLength(1)
    expect(deletions(server)).toEqual([])
  })

  test('連後台的回應都沒有收到時不重送也不撤銷', async () => {
    const { app, server } = await openTokens()
    await press(app, rotate)
    await app.get('#token-label').setValue('new')
    await app.get('input[value=never]').setValue()
    server.reply = () => { throw new TypeError('Failed to fetch') }
    await submit(app)
    expect(server.changes).toHaveLength(1)
    expect(guide(app).exists()).toBe(false)
    expect(app.get('main').text()).toContain('換發已停止')
  })

  test('已達上限時說明原因，不先撤舊騰出名額', async () => {
    const { app, server } = await openTokens()
    server.reply = () => Response.json({ code: 'token-limit', title: '這個帳號已經有 60 枚 Token。' }, { status: 409 })
    await press(app, rotate)
    await app.get('#token-label').setValue('new')
    await app.get('input[value=never]').setValue()
    await submit(app)
    expect(app.get('dialog [role=alert]').text()).toContain('60 枚')
    await press(app, '取消')
    expect(guide(app).exists()).toBe(false)
    expect(deletions(server)).toEqual([])
  })

  test('取消撤銷後要重新確認才能再繼續，結束引導時不撤銷', async () => {
    const { app, server } = await reachSwitch()
    expect(await verify(app)).toBe(true)
    await press(app, '取消')
    expect((guide(app).get('input[type=checkbox]').element as HTMLInputElement).checked).toBe(false)

    await press(app, '先保留兩枚')
    expect(guide(app).exists()).toBe(false)
    expect(app.get('main').text()).toContain('換發已停止，舊的 Token 沒有撤銷。')
    expect(deletions(server)).toEqual([])
  })

  test.each([
    ['已經消失', (view: View) => { view.tokens.lastValue = view.tokens.lastValue!.slice(1) }, '已經不存在'],
    ['改由設定檔維護', (view: View) => { view.tokens.lastValue![0]!.provisioned = true }, '設定檔'],
    ['帳號改由設定檔維護', (view: View) => { view.user!.provisioned = true }, '設定檔'],
    ['撤銷被停用', (view: View) => { view.capabilities.find((c) => c.id === 'tokens.others.revoke')!.enabled = false }, '停用'],
    ['讀不到現況', (view: View) => { Object.assign(view.tokens, { state: 'timeout', reason: '逾時。' }) }, '無法確認'],
  ])('驗證後發現舊的%s時不開啟撤銷', async (_, spoil, reason) => {
    const { app, server } = await reachSwitch()
    const view = structuredClone(server.content[path])
    spoil(view)
    server.content[path] = view

    expect(await verify(app)).toBe(false)
    expect(app.get('main').text()).toContain(reason)
    expect(deletions(server)).toEqual([])
  })

  test('重新讀取失敗時不以舊清單撤銷，恢復後可以再試', async () => {
    const { app, server } = await reachSwitch()
    server.offline = true
    expect(await verify(app)).toBe(false)
    expect(app.get('main').text()).toContain('無法確認')
    server.offline = false
    expect(await verify(app)).toBe(true)
    expect(deletions(server)).toEqual([])
  })

  test('離頁後引導消失，回來只剩獨立撤銷', async () => {
    const { app, server, router } = await reachSwitch()
    expect(guide(app).text()).toContain('離開或重新載入這個頁面會結束引導')
    await router.push('/accounts')
    await settle()
    await router.push('/accounts/ups/tokens')
    await settle()
    expect(guide(app).exists()).toBe(false)
    expect(deletions(server)).toEqual([])
  })

  test.each([0, 1000])('舊 Token 距到期 %i 毫秒，切換期間不宣稱有效', async remaining => {
    const server = useFakeServer({ authenticated: true })
    server.content[path].tokens.lastValue![0]!.expiresAt = '2026-12-01T00:00:00Z'
    const expiry = Date.parse('2026-12-01T00:00:00Z')
    vi.setSystemTime(expiry - remaining)
    try {
      const { app } = await open('/accounts/ups/tokens')
      await press(app, rotate)
      expect(app.get('dialog').text()).toContain(remaining ? '將於' : '已到期')
      await press(app, '取消')
      await replace(app, server)
      vi.setSystemTime(expiry + 1000)
      await press(app, '我已保存，關閉')
      expect(guide(app).text()).toContain('到期')
      expect(guide(app).text()).not.toMatch(/繼續有效|仍然有效/)
      expect(deletions(server)).toEqual([])
    } finally {
      vi.useRealTimers()
    }
  })

  test.each(['卸載', '失效'])('換發回應晚於%s不會重新顯示明文', async reason => {
    const { app, server, router } = await openTokens()
    let release = () => {}
    server.hold = new Promise(resolve => { release = resolve })
    server.holdPath = path
    await replace(app, server)
    if (reason === '失效') server.authenticated = false
    await router.push('/accounts')
    await settle()
    release()
    await settle()
    expect(router.currentRoute.value.path).toBe(reason === '失效' ? '/login' : '/accounts')
    if (reason === '卸載') {
      await router.push('/accounts/ups/tokens')
      await settle()
      expect(app.text()).toContain('建立途中離頁')
    }
    expect(app.html().includes(secret)).toBe(false)
    expect(deletions(server)).toEqual([])
  })

  test.each(['建立', '換發'])('%s在離頁後才回應時不得再次顯示明文', async kind => {
    const { app, server } = await openTokens()
    let release = () => {}
    server.hold = new Promise(resolve => { release = resolve })
    server.holdPath = path
    if (kind === '建立') await create(app, server)
    else await replace(app, server)
    window.dispatchEvent(new Event('pagehide'))
    release()
    await settle()
    expect(app.find('dialog').exists()).toBe(false)
    expect(app.html().includes(secret)).toBe(false)
    expect(app.text()).toContain('核對清單')
    expect(guide(app).exists()).toBe(false)
    expect(server.changes.map(change => change.call)).toEqual([`POST ${path}`])
  })

  test.each(['保存明文前', '等待驗證時'])('%s離開網頁，還原後不會繼續引導', async (moment) => {
    const { app, server } = moment === '等待驗證時' ? await reachSwitch() : await openTokens()
    if (moment === '保存明文前') await replace(app, server)
    window.dispatchEvent(new Event('pagehide'))
    await settle()

    expect(guide(app).exists()).toBe(false)
    expect(app.get('main').text()).toContain('換發已停止')
    expect(document.documentElement.outerHTML).not.toContain(secret)
    expect(deletions(server)).toEqual([])
  })

  test('撤銷確認開啟時離開網頁，還原後不能接著撤銷', async () => {
    const { app, server } = await reachSwitch()
    expect(await verify(app)).toBe(true)
    window.dispatchEvent(new Event('pagehide'))
    await settle()

    expect(app.find('dialog').exists()).toBe(false)
    expect(guide(app).exists()).toBe(false)
    expect(app.get('main').text()).toContain('換發已停止')
    expect(deletions(server)).toEqual([])
  })

  test('撤銷送出後離開網頁，不宣稱沒有撤銷', async () => {
    const { app, server } = await reachSwitch()
    await verify(app)
    let release = () => {}
    server.hold = new Promise((resolve) => { release = resolve })
    server.holdPath = `${path}/aa11`
    await submit(app)
    window.dispatchEvent(new Event('pagehide'))
    release()
    await settle()

    expect(app.get('main').text()).toContain('撤銷可能已經送出')
    expect(app.get('main').text()).not.toContain('沒有撤銷')
    expect(deletions(server)).toHaveLength(1)
  })

  test.each([
    ['結束引導', (app: VueWrapper) => press(app, '先保留兩枚')],
    ['取消勾選', (app: VueWrapper) => guide(app).get('input[type=checkbox]').setValue(false)],
  ])('核對現況期間%s時不開啟撤銷', async (_, interrupt) => {
    const { app, server } = await reachSwitch()
    let release = () => {}
    server.hold = new Promise((resolve) => { release = resolve })
    server.holdPath = path
    await verify(app)
    await interrupt(app)
    release()
    await settle()

    expect(app.find('dialog').exists()).toBe(false)
    expect(deletions(server)).toEqual([])
  })

  test('引導期間仍可獨立緊急撤銷，之後引導不再繼續', async () => {
    const { app, server } = await reachSwitch()
    await press(app, '撤銷  tk_…1234')
    expect(guide(app).exists()).toBe(false)
    expect(app.get('main').text()).toContain('請核對清單與到期時間')
    await submit(app)
    expect(deletions(server)).toEqual([{ call: `DELETE ${path}/bb22`, body: undefined }])
  })

  test.each([
    ['設定檔維護', (view: View) => { view.tokens.lastValue![0]!.provisioned = true }],
    ['不能建立', (view: View) => { view.capabilities.find((c) => c.id === 'tokens.others.create')!.enabled = false }],
    ['不能撤銷', (view: View) => { view.capabilities.find((c) => c.id === 'tokens.others.revoke')!.enabled = false }],
  ])('%s時沒有換發入口', async (_, spoil) => {
    const server = useFakeServer({ authenticated: true })
    spoil(server.content[path])
    const { app } = await open('/accounts/ups/tokens')
    expect(app.findAll('button').map((button) => button.attributes('aria-label'))).not.toContain(rotate)
  })
})

type View = ReturnType<typeof useFakeServer>['content'][typeof path]
