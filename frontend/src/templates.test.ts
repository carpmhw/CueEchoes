import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, describe, expect, test, vi } from 'vitest'
import { compareLines } from './templates'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

const at = '2026-12-25T06:03:00Z'
type Server = ReturnType<typeof useFakeServer>

/** 依文字按下按鈕，包含對話框內的按鈕。 */
async function press(label: string) {
  const button = [...document.querySelectorAll('button')].find((item) => (item.getAttribute('aria-label') ?? item.textContent!).trim() === label)
  if (!button) throw new Error(`找不到按鈕：${label}`)
  button.click()
  await settle()
}
/** 欄位目前的文字。 */
const value = (app: VueWrapper, name: string) => app.get<HTMLInputElement>(`main form [name=${name}]`).element.value
/** 目前畫面的文字。 */
const text = (app: VueWrapper) => app.get('main').text().replace(/\s+/g, ' ')

/** 加入一份草稿，後面的內容依序成為新的修訂。 */
function seed(server: Server, id: string, name: string, ...yamls: string[]) {
  server.drafts[id] = yamls.map((yaml, index) => ({ templateId: id, number: index + 1, name, displayName: '', description: '', yaml, createdAt: at,
    restoredFrom: null, testedAt: null, testedName: null, testOutcome: null, testReceived: null }))
  const view = { id, name, displayName: '', description: '', revision: yamls.length, updatedAt: at, archivedAt: null, link: null, test: null, status: 'untested' as const }
  server.content['/api/notification-templates'].items.push(view)
  return view
}

/** 開啟一份已有的草稿。 */
async function openDraft(...yamls: string[]) {
  const server = useFakeServer({ authenticated: true })
  seed(server, 'd1', 'ce-proxmox', ...yamls)
  const opened = await open('/templates')
  await press('開啟 ce-proxmox')
  return { server, ...opened }
}

/** 選擇要匯入的檔案。 */
async function pick(app: VueWrapper, name: string, content: BlobPart) {
  const input = app.get<HTMLInputElement>('input[type=file]')
  Object.defineProperty(input.element, 'files', { configurable: true, value: [new File([content], name)] })
  await input.trigger('change')
  await settle()
}

describe('清單', () => {
  test('內建參考唯讀並以不同名稱複製', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/templates')
    await press('檢視 github')
    expect(document.activeElement?.textContent).toContain('github')
    expect(app.get<HTMLTextAreaElement>('#template-yaml').element.readOnly).toBe(true)
    expect(app.findAll('main button').map((b) => b.text())).not.toContain('建立草稿')

    await press('複製成草稿')
    expect([value(app, 'name'), value(app, 'yaml')]).toEqual(['', 'title: |\n  {{ .action | title }}\n'])
    await app.get('[name=name]').setValue('my-github')
    await app.get('main form').trigger('submit')
    await settle()
    expect(server.changes).toEqual([{ call: 'POST /api/notification-templates', body: {
      name: 'my-github', displayName: '', description: '', yaml: 'title: |\n  {{ .action | title }}\n', imported: false } }])
    expect(text(app)).toContain('修訂 1')
  })

  test('部署停用時隱藏入口，仍可查看與匯出', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/notification-templates'].editable = false
    seed(server, 'd1', 'ce-proxmox', 'title: a')
    const { app } = await open('/templates')
    expect(app.find('header nav a[href="/templates"]').exists()).toBe(false)
    expect(text(app)).toContain('已停用模板編輯')
    await press('開啟 ce-proxmox')
    expect(app.get<HTMLTextAreaElement>('#template-yaml').element.readOnly).toBe(true)
    const labels = app.findAll('main button').map((b) => b.text())
    expect(labels).toContain('匯出 ce-proxmox.yml')
    for (const label of ['新增草稿', '儲存新修訂', '封存', '檢查與預覽']) expect(labels).not.toContain(label)
  })
})

describe('編輯', () => {
  test('沒有修改時直接離開，修改後先確認，登出時清除', async () => {
    const { app, router } = await openDraft('title: a')
    await router.push('/topics')
    expect(router.currentRoute.value.path).toBe('/topics')
    await router.push('/templates')
    await settle()
    await press('開啟 ce-proxmox')

    app.get<HTMLElement>('#template-payload').element.focus()
    await app.get('#template-payload').setValue('{"a":1}')
    const event = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(event)
    expect(event.defaultPrevented).toBe(true)
    void router.push('/topics')
    await settle()
    expect(document.querySelector('dialog[open]')?.textContent).toContain('捨棄')
    await press('繼續編輯')
    expect(router.currentRoute.value.path).toBe('/templates')
    expect(document.activeElement?.id).toBe('template-payload')
    expect(value(app, 'payload')).toBe('{"a":1}')

    await app.findAll('header button').find((b) => b.text() === '登出')!.trigger('click')
    await settle()
    expect(router.currentRoute.value.name).toBe('login')
    expect(document.body.innerHTML).not.toContain('{"a":1}')
  })

  test('切換到另一份草稿前先確認', async () => {
    const { app, server } = await openDraft('title: a')
    await press('關閉')
    expect(document.activeElement?.getAttribute('aria-label')).toBe('開啟 ce-proxmox')
    seed(server, 'd2', 'other', 'title: other')
    await press('重新整理')
    await press('開啟 ce-proxmox')
    await app.get('#template-yaml').setValue('title: mine')
    await press('開啟 other')
    await press('繼續編輯')
    expect(value(app, 'yaml')).toBe('title: mine')
    await press('開啟 other')
    await press('捨棄修改')
    expect(value(app, 'yaml')).toBe('title: other')
  })

  test('預覽只顯示純文字，改動後失效，晚到的結果不顯示', async () => {
    const { app, server } = await openDraft('title: a')
    await press('載入範例 JSON')
    expect(JSON.parse(value(app, 'payload')).severity).toBe('warning')
    await press('檢查與預覽')
    expect(document.activeElement?.textContent).toBe('檢查結果')
    expect(app.get('#template-preview').text()).toContain('<b>純文字</b>')
    expect(app.find('#template-preview b').exists()).toBe(false)
    expect(app.get('#template-preview').text()).toContain('優先度 4')
    expect(server.changes.at(-1)!.body).toEqual({ yaml: 'title: a', payload: value(app, 'payload') })

    let release = () => {}
    server.hold = new Promise((resolve) => { release = resolve })
    server.holdPath = '/api/notification-templates/validate'
    await press('檢查與預覽')
    await app.get('#template-yaml').setValue('title: b')
    release()
    await settle()
    expect(app.find('#template-preview').exists()).toBe(false)
  })

  test('錯誤指出行列並移到欄位', async () => {
    const { app, server } = await openDraft('title: a\nurl: b')
    server.rejectTemplate = () => Response.json({ code: 'invalid-input', field: 'yaml', line: 2, column: 1, title: '只能使用 title' }, { status: 400 })
    await app.get('main form').trigger('submit')
    await settle()
    const editor = app.get<HTMLTextAreaElement>('#template-yaml')
    expect(document.activeElement).toBe(editor.element)
    expect(editor.element.selectionStart).toBe(9)
    expect(editor.attributes('aria-invalid')).toBe('true')
    expect(document.getElementById(editor.attributes('aria-describedby')!.split(' ').at(-1)!)?.textContent).toContain('第 2 行，第 1 欄。只能使用 title')
  })

  test('提示格式與圖示由發送端指定，不寫入模板', async () => {
    const { app } = await openDraft('title: a')
    for (const part of ['X-Markdown', 'X-Icon']) expect(app.get('#template-yaml-hint').text()).toContain(part)
  })

  test('其他視窗先更新時保留輸入，可比對、另存或載入最新', async () => {
    const { app, server } = await openDraft('title: a')
    await app.get('#template-yaml').setValue('title: mine')
    const view = server.content['/api/notification-templates'].items[0]!
    server.content['/api/notification-templates'].items = [{ ...view, revision: 2 }]
    server.drafts.d1!.push({ ...server.drafts.d1![0]!, number: 2, yaml: 'title: theirs' })
    await app.get('main form').trigger('submit')
    await settle()
    expect(value(app, 'yaml')).toBe('title: mine')
    expect(app.get('[role=alert]').text()).toContain('其他視窗')
    await press('比對最新修訂')
    expect(app.findAll('#template-conflict [data-change]').map((line) => line.attributes('data-change') + line.get('code').text())).toEqual(['removedtitle: theirs', 'addedtitle: mine'])
    await press('改存成另一份草稿')
    expect([value(app, 'name'), value(app, 'yaml')]).toEqual(['', 'title: mine'])
    expect(server.drafts.d1!.at(-1)!.yaml).toBe('title: theirs')
  })

  test('衝突後載入最新修訂', async () => {
    const { app, server } = await openDraft('title: a')
    const view = server.content['/api/notification-templates'].items[0]!
    server.content['/api/notification-templates'].items = [{ ...view, revision: 2 }]
    server.drafts.d1!.push({ ...server.drafts.d1![0]!, number: 2, yaml: 'title: theirs' })
    await app.get('#template-yaml').setValue('title: mine')
    await app.get('main form').trigger('submit')
    await settle()
    await press('捨棄輸入並載入最新')
    expect(value(app, 'yaml')).toBe('title: theirs')
    expect(text(app)).toContain('修訂 2')
  })

  test('沒有收到回應時保留輸入，請使用者先核對', async () => {
    const { app, server } = await openDraft('title: a')
    await app.get('#template-yaml').setValue('title: mine')
    server.rejectTemplate = () => { throw new TypeError('Failed to fetch') }
    await app.get('main form').trigger('submit')
    await settle()
    expect(value(app, 'yaml')).toBe('title: mine')
    expect(app.get('main form [role=alert]').text()).toContain('可能已經儲存')
  })
})

describe('不遺失尚未儲存的內容', () => {
  test('其他視窗封存後保留輸入並在離開前確認', async () => {
    const { app, server, router } = await openDraft('title: a')
    await app.get('#template-yaml').setValue('title: mine')
    const list = server.content['/api/notification-templates']
    list.items = [{ ...list.items[0]!, archivedAt: at }]
    await press('重新整理')
    expect(app.get('main [role=alert]').text()).toContain('另存副本')
    void router.push('/topics')
    await settle()
    expect(document.querySelector('dialog[open]')?.textContent).toContain('捨棄')
    await press('繼續編輯')
    await press('另存副本')
    expect(value(app, 'yaml')).toBe('title: mine')
    expect(app.get<HTMLTextAreaElement>('#template-yaml').element.readOnly).toBe(false)
  })

  test('讀取另一份草稿時鎖定原本的編輯區，失敗後解除', async () => {
    const { app, server } = await openDraft('title: a')
    seed(server, 'd2', 'other', 'title: other')
    await press('重新整理')
    let release = () => {}
    server.hold = new Promise((resolve) => { release = resolve })
    server.holdPath = '/api/notification-templates/d2'
    await press('開啟 other')
    const editor = app.get('main section[aria-labelledby=template-heading]')
    expect(editor.attributes('inert')).toBeDefined()
    server.failPath = server.holdPath
    release()
    await settle()
    expect(editor.attributes('inert')).toBeUndefined()
    expect(app.get('main [role=alert]').text()).toContain('後台發生錯誤')
  })

  test('回復失敗時說明原因，不移走焦點', async () => {
    const { app, server } = await openDraft('title: a', 'title: b')
    await press('版本紀錄')
    server.rejectTemplate = () => Response.json({ code: 'name-exists', title: '舊名稱已被使用' }, { status: 409 })
    const button = [...document.querySelectorAll('button')].find((item) => item.textContent!.trim() === '回復修訂 1')!
    button.focus()
    await press('回復修訂 1')
    expect(app.get('main form [role=alert]').text()).toContain('舊名稱已被使用')
    expect(document.activeElement).toBe(button)
  })
})

describe('版本與交換', () => {
  test('比對歷史並回復成新修訂', async () => {
    const { app, server } = await openDraft('title: a\nmessage: same', 'title: b\nmessage: same')
    await press('版本紀錄')
    await press('比對修訂 1')
    expect(app.findAll('#template-history [data-change]').map((line) => `${line.attributes('data-change')} ${line.get('code').text()}`)).toEqual([
      'removed title: a', 'added title: b', 'same message: same'])
    await press('回復修訂 1')
    expect(server.changes.at(-1)).toEqual({ call: 'POST /api/notification-templates/d1/restore', body: { revision: 2, from: 1 } })
    expect(value(app, 'yaml')).toBe('title: a\nmessage: same')
    expect(text(app)).toContain('由修訂 1 回復')
  })

  test('匯入先檢視，取消不寫入，名稱不取自檔名', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/templates')
    await pick(app, '../secret.yml', '\ufefftitle: 中文')
    expect([value(app, 'name'), value(app, 'yaml')]).toEqual(['', 'title: 中文'])
    expect(text(app)).not.toContain('secret')
    expect(server.changes.map((c) => c.call)).toEqual(['POST /api/notification-templates/validate'])
    await press('取消匯入')
    await press('捨棄修改')
    expect(app.find('#template-yaml').exists()).toBe(false)

    await pick(app, 'a.yaml', 'title: 中文')
    await app.get('[name=name]').setValue('mine')
    await app.get('main form').trigger('submit')
    await settle()
    expect(server.changes.at(-1)!.body).toMatchObject({ name: 'mine', yaml: 'title: 中文', imported: true })
  })

  test.each([['a.txt', 'title: a', '.yml'], ['a.yml', 'a'.repeat(32769), '32 KiB'], ['a.yml', new Uint8Array([0x74, 0xff]), 'UTF-8']])('拒絕匯入 %s', async (name, content, reason) => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/templates')
    await pick(app, name, content)
    expect(app.get('[role=alert]').text()).toContain(reason)
    expect(app.find('#template-yaml').exists()).toBe(false)
    expect(server.changes).toEqual([])
  })

  test('匯出已儲存的修訂，檔名使用草稿名稱', async () => {
    const { app, server } = await openDraft('title: a')
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:x', revokeObjectURL: () => {} }))
    await app.get('#template-yaml').setValue('title: unsaved')
    await press('匯出 ce-proxmox.yml')
    expect(server.calls.at(-1)).toBe('GET /api/notification-templates/d1/revisions/1/export')
    expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe('ce-proxmox.yml')
    click.mockRestore()
  })
})

describe('安裝對應', () => {
  test('改過的草稿不沿用先前的實測結果', async () => {
    const server = useFakeServer({ authenticated: true })
    const view = seed(server, 'd1', 'ce-proxmox', 'title: a', 'title: b')
    Object.assign(view, { link: { name: 'ce-proxmox', revision: 1, linkedAt: at }, test: { revision: 1, name: 'ce-proxmox', at, outcome: 'succeeded', received: true } })
    server.content['/api/notification-templates'].registered = [{ id: 'reg', name: 'ce-proxmox' }]
    const { app } = await open('/templates')
    await press('開啟 ce-proxmox')
    const status = app.get('#template-install').text().replace(/\s+/g, ' ')
    expect(status).toContain('修訂 2 尚未驗證')
    expect(status).toMatch(/修訂 1.*實測成功/)
    expect(status).toContain('不代表檔案內容與草稿相同')
    const link = app.get('#template-install a[href="/test?template=reg"]')
    expect(link.text()).toContain('發送到上游已安裝版本')

    await press('記錄已安裝修訂 2')
    expect(server.changes.at(-1)).toEqual({ call: 'POST /api/notification-templates/d1/link', body: { revision: 2 } })
  })

  test('封存前提示引用位置，取消不寫入，封存後唯讀', async () => {
    const { app, server } = await openDraft('title: a')
    await press('封存')
    expect(document.querySelector('dialog[open]')?.textContent).toContain('不會刪除 ntfy')
    await press('取消')
    expect(server.changes).toEqual([])
    await press('封存')
    await press('確認封存')
    expect(server.changes.at(-1)).toEqual({ call: 'POST /api/notification-templates/d1/archive', body: { revision: 1 } })
    expect(app.get<HTMLTextAreaElement>('#template-yaml').element.readOnly).toBe(true)
  })

  test('複製範例不含輸入內容也不發送', async () => {
    const { app, server } = await openDraft('title: PRIVATE')
    await app.get('#template-payload').setValue('{"k":"PRIVATE"}')
    const writeText = vi.fn(async () => {})
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator), { clipboard: { writeText } }))
    const count = server.calls.length
    for (const button of app.findAll('#template-usage button')) await button.trigger('click')
    await settle()
    vi.unstubAllGlobals()
    const copied = writeText.mock.calls.flat().join('\n')
    expect(writeText).toHaveBeenCalledTimes(2)
    for (const expected of ['https://ntfy.example.com/cueechoes-test', 'your-template', '$NTFY_TOKEN']) expect(copied).toContain(expected)
    for (const secret of ['PRIVATE', 'ce-proxmox', location.host]) expect(copied).not.toContain(secret)
    expect(server.calls).toHaveLength(count)
  })
})

test('行差異保留順序，過大時改為整段替換', () => {
  const show = (lines: ReturnType<typeof compareLines>) => lines.map(({ change, text }) => `${{ same: ' ', added: '+', removed: '-' }[change]}${text}`)
  expect(show(compareLines('a\nb\nc', 'a\nc\nd'))).toEqual([' a', '-b', ' c', '+d'])
  expect(show(compareLines('a', 'a'))).toEqual([' a'])
  const [old, next] = ['x\n'.repeat(5000), 'y\n'.repeat(5000)]
  expect(compareLines(`s\n${old}`, `s\n${next}`)).toHaveLength(10002)
})
