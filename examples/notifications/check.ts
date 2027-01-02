// 離線檢查範例資料，不連線、不執行 Go 模板，也不發送通知。從儲存庫根目錄執行：node examples/notifications/check.ts
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { readdirSync, readFileSync } from 'node:fs'
import { findIncompatibility, type ExampleFormat } from './compatibility.ts'

interface Case {
  id: string
  source: string
  label: string
  template: Exclude<ExampleFormat, 'root'> | null
  payload: Record<string, any>
  expected: { titleIncludes?: string; messageIncludes?: string; priority?: number; rejectBeforePublish?: string }
}

/** 讀取同一個目錄的檔案。 */
const read = (name: string) => readFileSync(new URL(name, import.meta.url), 'utf8')

/** 依 PVE 的做法展開 Body：escape 把值轉成 JSON 字串的內容，其他變數原樣帶入。 */
const expand = (body: string, values: Record<string, string>) =>
  JSON.parse(body.replace(/\{\{ (escape )?(\w+) \}\}/g, (_, escape, name) => escape ? JSON.stringify(values[name]).slice(1, -1) : values[name]!)) as unknown

const cases = JSON.parse(read('cases.json')) as Case[]
const evidence = JSON.parse(read('evidence.json')) as { sha256: Record<string, string> }

// 資料改過後，先前的實測紀錄就不再適用；重新執行契約測試後才能更新。
for (const [name, expected] of Object.entries(evidence.sha256))
  assert.equal(createHash('sha256').update(read(name)).digest('hex'), expected, `${name} 已變更，請重新實測並更新 evidence.json`)
assert.deepEqual(Object.keys(evidence.sha256), ['cases.json', 'ce-proxmox.yml', 'ce-cloudflare.yml', 'cloudflare-webhook.json', 'pve-root-body.json', 'pve-template-body.json'])

const yaml = read('ce-proxmox.yml')
assert.deepEqual(yaml.trim().split('\n').map((line) => line.split(':')[0]), ['title', 'message', 'priority'])
for (const term of ['.title', '.message', '.severity', '"error" }}5', '"warning" }}4', '{{ else }}3']) assert.ok(yaml.includes(term), term)
assert.equal(read('ce-cloudflare.yml'), "title: 'Cloudflare{{ with .policy_name }} · {{ . }}{{ end }}'\nmessage: '{{ .text }}'\npriority: '3'\n")

// 所有檔案只能指向保留給文件使用的網域，不含私人位址、憑證或實際主機。
for (const name of readdirSync(new URL('.', import.meta.url)).filter((name) => /\.(json|yml|md)$/.test(name))) {
  const text = read(name)
  for (const [, host] of text.matchAll(/https?:\/\/([^/"\\\s`]+)/g)) assert.match(host!, /(^|\.)example\.com$/, `${name}：網址不是範例網域`)
  assert.doesNotMatch(text, /tk_\w{8}|bearer \w{8}|\b\d{1,3}(\.\d{1,3}){3}\b|\.(local|lan|internal)\b/i, `${name}：含有憑證或 IP 位址`)
}

assert.equal(new Set(cases.map(({ id }) => id)).size, cases.length, '識別碼重複')
for (const { id, source, label, template, payload, expected } of cases) {
  assert.ok(/^[a-z0-9-]+$/.test(id) && source && label, `${id}：缺少識別碼、來源或名稱`)
  assert.ok(Buffer.byteLength(JSON.stringify(payload)) <= 32 * 1024, `${id}：超過試送上限`)
  assert.equal(findIncompatibility(template ?? 'root', payload), expected.rejectBeforePublish ?? null, id)
  if (expected.rejectBeforePublish) continue

  assert.ok(expected.titleIncludes && expected.messageIncludes, `${id}：缺少預期文字`)
  const [title, message] = {
    root: () => [payload.title, payload.message],
    'ce-proxmox': () => [`[PVE] ${payload.title}`, payload.message],
    'ce-cloudflare': () => [payload.policy_name ? `Cloudflare · ${payload.policy_name}` : 'Cloudflare', payload.text],
    grafana: () => [payload.title, payload.message],
    github: () => [`#${payload.issue.number} ${payload.issue.title}`, payload.issue.html_url],
    alertmanager: () => [`${payload.status === 'resolved' ? 'Resolved' : 'Alert'}: ${payload.alerts[0].labels.alertname}`, payload.alerts[0].annotations.summary],
  }[template ?? 'root']()
  assert.ok(title.includes(expected.titleIncludes) && message.includes(expected.messageIncludes), `${id}：預期文字與資料不符`)
  assert.equal(expected.priority, template === 'ce-proxmox' ? ({ info: 3, warning: 4, error: 5 } as Record<string, number>)[payload.severity] : template === 'ce-cloudflare' ? 3 : payload.priority, `${id}：預期優先度`)
}

// 格式與圖示的示範：首行直接說出事件與結果，不支援 Markdown 的客戶端也看得懂。
for (const [id, first] of [['pve-root-markdown', '**備份成功**'], ['grafana-root-markdown', '**節點離線，告警中**']] as const) {
  const item = cases.find((item) => item.id === id)!
  assert.equal(item.template, null, id)
  assert.equal(item.payload.markdown, true, id)
  assert.match(item.payload.icon, /^https:\/\/cdn\.example\.com\/icons\/[a-z]+\.png$/, id)
  assert.equal(item.payload.message.split('\n')[0], first, id)
}
for (const { id, template, payload } of cases)
  if (template) assert.ok(!('markdown' in payload) && !('icon' in payload), `${id}：模板事件不含格式與圖示`)

// PVE 的兩種 Body 展開後必須就是範例的資料，說明與實測才不會各走各的。
const { payload } = cases.find(({ id }) => id === 'pve-warning')!
assert.deepEqual(expand(read('pve-root-body.json'), payload), cases.find(({ id }) => id === 'pve-root')!.payload)
for (const item of cases.filter(({ id }) => ['pve-info', 'pve-warning', 'pve-error'].includes(id)))
  assert.deepEqual(expand(read('pve-template-body.json'), item.payload), item.payload, item.id)

// Cloudflare 送來的事件有其他欄位，轉送後只留下範例中的兩個；純文字與模板的結果必須相同。
const webhook = JSON.parse(read('cloudflare-webhook.json')) as Record<string, any>
assert.deepEqual({ text: webhook.text, policy_name: webhook.policy_name }, cases.find(({ id }) => id === 'cloudflare-alert')!.payload)
assert.ok(Object.keys(webhook).length > 2, 'Cloudflare：事件要有不採用的欄位')
const root = cases.find(({ id }) => id === 'cloudflare-root')!.payload
assert.deepEqual([root.title, root.message, root.priority], [`Cloudflare · ${webhook.policy_name}`, webhook.text, 3])

const sources = Map.groupBy(cases, ({ source }) => source)
assert.deepEqual([...sources.keys()].sort(), ['Alertmanager', 'Cloudflare', 'GitHub', 'Grafana', 'Proxmox', 'Synology', 'UPS'])
for (const [source, items] of sources) {
  const rejected = items.filter(({ expected }) => expected.rejectBeforePublish).length
  assert.ok(items.length - rejected >= 2 && rejected >= 1, `${source}：至少要有兩筆有效狀態與一筆反例`)
  const states = new Set(items.filter(({ expected }) => !expected.rejectBeforePublish).map(({ payload }) => payload.severity ?? payload.status ?? payload.action ?? payload.policy_name))
  assert.ok(states.size >= 2, `${source}：有效範例要有兩種以上的狀態`)
}
// 兩種 UPS 的資料來源不同，各自都要能從標題辨認告警與恢復。
for (const meter of ['NUT', 'SNMP']) for (const status of ['firing', 'resolved'])
  assert.ok(cases.some(({ source, payload }) => source === 'UPS' && payload.status === status && payload.title.endsWith(`UPS（${meter}）`)), `UPS：缺少 ${meter} 的 ${status}`)
const rejected = cases.filter(({ expected }) => expected.rejectBeforePublish).length
console.log(`離線檢查通過：${cases.length} 筆（有效 ${cases.length - rejected}、反例 ${rejected}），${sources.size} 個來源。沒有連線或發送通知。`)
