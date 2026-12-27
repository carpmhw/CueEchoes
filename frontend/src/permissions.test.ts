import { expect, test } from 'vitest'
import cases from '../../tests/contract/permission-cases.json'
import { fresh } from './testing/fakeServer'
import { inspect, simulate } from './permissions'
import { findEffectiveRule } from './changes'

/** 以隔離實測的規則建立同一次觀測，期望值直接取自共用案例。 */
function snapshot(item: typeof cases[number]) {
  const rules = item.rules.map(([username, topic, permission]) => ({ username: username!, topic: topic!, permission: permission!, provisioned: false }))
  const users = fresh([{ username: 'lab-user', role: 'user', provisioned: false, version: 'a' },
    { username: 'lab-admin', role: 'admin', provisioned: false, version: 'b' }])
  return { users, observedAt: users.lastSuccessAt!, upstreamVersion: fresh('2.39.0'), access: fresh({ rules, defaultAccess: 'deny-all' }) }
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
