import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Reporter, TestCase, TestResult } from '@playwright/test/reporter'

const lines = ['<i>測試🙂</i>', '字'.repeat(80), '中文🙂', 'a'.repeat(100), 'CE_TEMPLATE_PRIVATE_INPUT', 'CE_TEMPLATE_OUTPUT', 'CE_DRAFT_TEXT', 'CE_SAMPLE_JSON']

/** 測試失敗時，Playwright 會把欄位內容與操作參數寫進報告。等所有報告完成後，把當次的密碼、Token 與設定碼換掉，包含測試中建立的 Token。 */
export default class RedactSecrets implements Reporter {
  // 清單報告會引用失敗的程式行；發送通知的案例只輸出測試位置，避免洩漏欄位內容。
  onTestEnd(test: TestCase, result: TestResult) {
    if (!/(testNotifications|templates|examples)\.spec\.ts$/.test(test.location.file)) return
    for (const error of result.errors) {
      for (const key of ['message', 'stack', 'snippet', 'value'] as const) {
        const original = error[key]
        if (original) error[key] = lines.reduce((text, line) => text.replaceAll(line, '***'), original)
      }
    }
  }

  /** 在其他報告都寫完之後執行。 */
  async onExit() {
    // 錯誤快照會分行顯示純文字預覽及輸入值，因此逐行遮罩。
    const secrets = [process.env.E2E_PASSWORD!, process.env.E2E_TOKEN!, ...lines.map(line => Buffer.from(line).toString('latin1'))]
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
