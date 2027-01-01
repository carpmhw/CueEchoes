import { expect, test } from 'vitest'
import cases from '../../tests/contract/permission-cases.json'
import { fresh } from './testing/fakeServer'
import { inspect, simulate, suggestAccounts } from './permissions'
import { findEffectiveRule } from './changes'

/** 以隔離實測的規則建立同一次觀測，期望值直接取自共用案例。 */
function snapshot(item: typeof cases[number]) {
  const rules = item.rules.map(([username, topic, permission]) => ({ username: username!, topic: topic!, permission: permission!, provisioned: false }))
  const users = fresh([{ username: 'lab-user', role: 'user', provisioned: false, version: 'a' },
    { username: 'lab-admin', role: 'admin', provisioned: false, version: 'b' }])
  return { users, observedAt: users.lastSuccessAt!, upstreamVersion: fresh('2.41.0'), access: fresh({ rules, defaultAccess: 'deny-all' }) }
}

test.each(cases)('$topic 符合隔離讀寫結果，順序不影響判斷', item => {
  const data = snapshot(item)
  for (let i = 0; i < 2; i++) {
    const result = inspect(data, item.user, item.topic)
    expect(result).toMatchObject({ read: item.read, write: item.write, source: item.source })
    if (item.source === 'unknown') {
      expect(result.reason).toContain('同順位')
      expect(result.candidates).toHaveLength(2)
      expect(findEffectiveRule(data.access.lastValue!.rules, item.user, item.topic)).toBeNull()
      expect(result.candidates.every(c => !c.reason.includes('覆蓋'))).toBe(true)
    }
    data.access.lastValue!.rules.reverse()
  }
})

test('過寬方向、被覆蓋的精確拒絕與候選來源分開說明', () => {
  const data = snapshot(cases.find(c => c.topic === 'p13-wide')!)
  data.access.lastValue!.rules.push({ username: '*', topic: 'p13-wide', permission: 'read-only', provisioned: true })
  const result = inspect(data, 'lab-user', 'p13-wide')
  expect(result.candidates[0]!.warning).toMatch(/生效.*發布.*清單外/)
  expect(result.candidates[1]!.reason).toMatch(/覆蓋.*可發布/)
  expect(result.candidates[1]!.warning).toBe('')
  expect(result.candidates[2]!.warning).toMatch(/候選.*讀取.*匿名/)
  expect(result.reason).toContain('仍可發布')
  expect(inspect(data, '*', 'other').warning).toBe('')
  data.access.lastValue!.defaultAccess = 'read-write'
  expect(inspect(data, '*', 'other').warning).toMatch(/預設.*讀取.*發布/)
  expect(inspect(data, 'lab-user', 'p13-wide').warning).toMatch(/預設.*候選.*讀取.*發布/)
})

test('一般帳號回退所有人規則時仍提醒精確拒絕被覆蓋', () => {
  const data = snapshot(cases.find(c => c.topic === 'p13-wide')!)
  for (const rule of data.access.lastValue!.rules) rule.username = '*'
  expect(inspect(data, 'lab-user', 'p13-wide').reason).toContain('仍可發布')
})

test('相同帳號與精確樣式仍生效時，模擬副本不構成來源改變', () => {
  const data = snapshot(cases.find(c => c.topic === 'p13_a')!)
  expect(simulate(data, 'lab-user', 'p13_a', 'deny-all')?.sourceChanged).toBe(false)
})

test('不依舊值、缺漏預設或未驗證版本猜測', () => {
  const data = snapshot(cases[0]!)
  for (const key of ['access', 'users', 'upstreamVersion'] as const) {
    const stale = structuredClone(data)
    stale[key].state = 'unreachable'
    expect(inspect(stale, 'lab-user', 'test')).toMatchObject({ read: 'unknown', write: 'unknown' })
  }
  data.upstreamVersion.state = 'unverified'
  expect(inspect(data, 'lab-admin', 'test').reason).toContain('版本')
  data.upstreamVersion.state = 'ok'
  data.access.lastValue!.defaultAccess = ''
  expect(inspect(data, '*', 'test').read).toBe('unknown')
})

test('副本模擬新增、替換、移除依序重現隔離實測，原始快照不變', () => {
  const item = cases.find(c => c.changes)!
  const data = snapshot(item)
  const rules = data.access.lastValue!.rules
  expect(simulate(data, item.user, item.topic, 'remove')).toBeUndefined()
  for (const [choice, read, write] of item.changes!) {
    const before = structuredClone(data)
    const result = simulate(data, item.user, item.topic, choice!)!
    expect(result.after).toMatchObject({ read, write })
    expect(data).toEqual(before)
    if (choice !== 'remove') {
      rules.splice(1, 1, { username: item.user, topic: item.topic, permission: choice!, provisioned: false })
    } else {
      expect(result.before.read).toBe('deny')
      expect(result.after.winner?.username).toBe('*')
      expect(result.sourceChanged).toBe(true)
    }
  }
})

test('結果未變仍分辨來源改變、萬用覆蓋與受保護情況', () => {
  const data = snapshot(cases.find(c => c.changes)!)
  const trial = (permission: string) => simulate(data, 'lab-user', 'p13-edit', permission)
  expect(trial('read-only')).toMatchObject({ sourceChanged: true, before: { read: 'allow' }, after: { read: 'allow', write: 'deny' } })
  expect(trial('read-write')!.after.write).toBe('allow')
  for (const name of ['*', 'lab-admin', 'other']) expect(simulate(data, name, 'p13-edit', 'deny-all')).toBeUndefined()
  expect(simulate(data, 'lab-user', 'p13-*', 'read-only')).toBeUndefined()
  expect(trial('invalid')).toBeUndefined()
  data.users.lastValue![0]!.provisioned = true
  expect(trial('read-only')).toBeUndefined()
  data.users.lastValue![0]!.provisioned = false
  const rules = data.access.lastValue!.rules
  rules.push({ username: 'lab-user', topic: 'p13-edit*', permission: 'read-write', provisioned: true })
  expect(trial('deny-all')).toMatchObject({ sourceChanged: false, after: { write: 'allow' } })
  rules.push({ username: 'lab-user', topic: 'p13-edit', permission: 'read-write', provisioned: true })
  expect(trial('remove')).toBeUndefined()
  expect(trial('deny-all')).toBeUndefined()
  rules.pop()
  data.access.state = 'timeout'
  expect(trial('deny-all')).toBeUndefined()
})

/** 一般帳號 a 到 e 與管理員 root 的觀測，規則以「帳號 主題 權限」表示。 */
function observed(...rules: string[]) {
  const users = fresh([...'abcde'].map((username) => ({ username, role: 'user', provisioned: false, version: username })).concat({ username: 'root', role: 'admin', provisioned: false, version: 'r' }))
  return { users, observedAt: users.lastSuccessAt!, upstreamVersion: fresh('2.41.0'), access: fresh({ defaultAccess: 'read-write', rules: rules.map((rule) => {
    const [username, topic, permission] = rule.split(' ') as [string, string, string]
    return { username, topic, permission, provisioned: false }
  }) }) }
}
/** 建議的精簡寫法：「帳號 權限」。 */
const brief = (found: ReturnType<typeof suggestAccounts>) => [found.publishers, found.subscribers].map((side) => side.map(({ username, permission }) => `${username} ${permission}`))

test('只列有專屬規則的一般帳號，依權限分到發送與訂閱', () => {
  const data = observed('c todo read-write', 'a todo write-only', 'b todo read-only', 'd todo deny-all', 'e to* read-write', '* todo read-write', 'root todo read-write', 'gone todo read-write', 'e Todo read-only')
  const found = suggestAccounts(data, 'todo')
  expect(brief(found)).toEqual([['a write-only', 'c read-write'], ['b read-only', 'c read-write']])
  expect(found).toMatchObject({ problem: '', uncertain: false })
  expect(brief(suggestAccounts(data, 'Todo'))).toEqual([[], ['e read-only']])
  // 輸入到一半的萬用樣式不是主題名稱。
  for (const name of ['', 'to', 'to*']) expect(brief(suggestAccounts(data, name)), name).toEqual([[], []])
})

test('專屬規則被萬用規則覆蓋時依實際生效的權限分類', () => {
  const found = suggestAccounts(observed('a todo read-only', 'a todo* write-only', 'b todo deny-all', 'b todo* read-only', 'c todo read-write', 'c todo* deny-all'), 'todo')
  expect(brief(found)).toEqual([['a write-only'], ['b read-only']])
  expect(found.uncertain).toBe(false)
})

test('無法判定實際權限時依專屬規則分類並標記', () => {
  const unverified = observed('a todo read-only', 'a todo* write-only')
  unverified.upstreamVersion.state = 'unverified'
  expect(brief(suggestAccounts(unverified, 'todo'))).toEqual([[], ['a read-only']])
  expect(suggestAccounts(unverified, 'todo').uncertain).toBe(true)
  expect(suggestAccounts(unverified, 'other').uncertain).toBe(false)

  // 專屬規則是拒絕時沒有可選入的帳號，但實際可能由別的規則放行，仍要說明無法確認。
  unverified.access.lastValue!.rules = [{ username: 'a', topic: 'todo', permission: 'deny-all', provisioned: false }]
  expect(suggestAccounts(unverified, 'todo')).toEqual({ problem: '', publishers: [], subscribers: [], uncertain: true })

  // 兩條同長且同樣可發布的萬用規則無法排出順序。
  const tied = suggestAccounts(observed('a todo read-only', 'a todo** write-only', 'a **todo read-write', 'b todo write-only'), 'todo')
  expect(brief(tied)).toEqual([['b write-only'], ['a read-only']])
  expect(tied.uncertain).toBe(true)
})

test.each(['access', 'users'] as const)('%s 只有舊資料時不建議並說明原因，未驗證版本的本次資料仍可用', (key) => {
  const data = observed('a todo write-only')
  data[key].state = 'unverified'
  expect(brief(suggestAccounts(data, 'todo'))[0]).toEqual(['a write-only'])
  Object.assign(data[key], { state: 'timeout', reason: '讀取沒有完成。' })
  expect(suggestAccounts(data, 'todo')).toEqual({ problem: '讀取沒有完成。', publishers: [], subscribers: [], uncertain: false })
})
