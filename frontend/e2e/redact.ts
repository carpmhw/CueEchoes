import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Reporter } from '@playwright/test/reporter'

/** 測試失敗時，Playwright 會把欄位內容與操作參數寫進報告。等所有報告完成後，把當次密碼換掉。 */
export default class RedactPassword implements Reporter {
  /** 在其他報告都寫完之後執行。 */
  async onExit() {
    const password = process.env.E2E_PASSWORD!
    const root = fileURLToPath(new URL('../../artifacts/e2e', import.meta.url))
    for (const entry of readdirSync(root, { recursive: true, withFileTypes: true })) {
      if (!entry.isFile()) continue
      const file = path.join(entry.parentPath, entry.name)
      // latin1 可無損往返，不會破壞圖片。
      const content = readFileSync(file, 'latin1')
      if (content.includes(password)) writeFileSync(file, content.replaceAll(password, '***'), 'latin1')
    }
  }
}
