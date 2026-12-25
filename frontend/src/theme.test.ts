import { beforeEach, expect, test } from 'vitest'
import { theme } from './theme'

const applied = () => document.querySelector<HTMLMetaElement>('meta[name="color-scheme"]')!.content

beforeEach(() => {
  document.head.innerHTML = '<meta name="color-scheme" content="light dark">'
  theme.value = 'system'
})

test.each(['light', 'dark'] as const)('選擇 %s 後套用並記住', (choice) => {
  theme.value = choice

  expect(applied()).toBe(choice)
  expect(localStorage.getItem('color-scheme')).toBe(choice)
})

test('改回跟隨系統時清除記錄', () => {
  theme.value = 'dark'
  theme.value = 'system'

  expect(applied()).toBe('light dark')
  expect(localStorage.getItem('color-scheme')).toBeNull()
})

test('其他分頁的變更會同步過來', () => {
  localStorage.setItem('color-scheme', 'dark')
  window.dispatchEvent(new StorageEvent('storage', { key: 'color-scheme', newValue: 'dark' }))

  expect(theme.value).toBe('dark')
  expect(applied()).toBe('dark')
})
