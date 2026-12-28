import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Reporter } from '@playwright/test/reporter'

/** 測試失敗時，Playwright 會把欄位內容與操作參數寫進報告。等所有報告完成後，把當次的密碼、Token 與設定碼換掉，包含測試中建立的 Token。 */
export default class RedactSecrets implements Reporter {
  /** 在其他報告都寫完之後執行。 */
  async onExit() {
    const secrets = [process.env.E2E_PASSWORD!, process.env.E2E_TOKEN!]
    const root = fileURLToPath(new URL('../../artifacts/e2e', import.meta.url))
    for (const entry of readdirSync(root, { recursive: true, withFileTypes: true })) {
      if (!entry.isFile()) continue
      const file = path.join(entry.parentPath, entry.name)
      // latin1 可無損往返，不會破壞圖片。
      const content = readFileSync(file, 'latin1')
      const redacted = secrets.reduce((text, secret) => text.replaceAll(secret, '***'), content).replace(/tk_[-_A-Za-z0-9]{29}/g, 'tk_***')
        .replace(/[A-HJKMNP-Z2-9]{4}(-[A-HJKMNP-Z2-9]{4}){2}/g, '***')
      if (redacted !== content) writeFileSync(file, redacted, 'latin1')
    }
  }
}
