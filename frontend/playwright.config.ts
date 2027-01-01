import { randomBytes } from 'node:crypto'
import { defineConfig, devices } from '@playwright/test'

// 設定檔會在每個 worker 重新載入，沿用主程序產生的密碼與 Token 才會與伺服器一致。
process.env.E2E_PASSWORD ??= randomBytes(16).toString('hex')
process.env.E2E_TOKEN ??= `tk_${randomBytes(15).toString('hex').slice(1)}`
const port = process.env.E2E_PORT ?? '8788'
process.env.E2E_NTFY_PORT ??= String(Number(port) + 1)

/** 以建置後的前端與真正的後端執行，每次都從空白資料庫與隨機密碼開始。 */
export default defineConfig({
  testDir: './e2e',
  // 登入限流依來源位址計次，所有測試共用同一個位址，因此依序執行。
  workers: 1,
  outputDir: '../artifacts/e2e/results',
  reporter: [['./e2e/redact.ts'], ['list'], ['json', { outputFile: '../artifacts/e2e/report.json' }]],
  use: {
    baseURL: `https://127.0.0.1:${port}`,
    // 臨時自簽憑證；使用 HTTPS 才驗得到只允許安全連線的 Cookie。
    ignoreHTTPSErrors: true,
    locale: 'zh-TW',
    timezoneId: 'Asia/Taipei',
    // 不開啟追蹤：壓縮檔會保存 Cookie 與輸入的密碼，無法用 redact.ts 遮罩。
    screenshot: 'only-on-failure',
  },
  projects: [
    { name: '窄螢幕', use: { ...devices['Desktop Chrome'], viewport: { width: 320, height: 568 }, hasTouch: true, isMobile: true } },
    { name: '桌面', use: { ...devices['Desktop Chrome'] } },
  ],
  webServer: {
    command: 'bash e2e/serve.sh',
    url: `https://127.0.0.1:${port}/login`,
    ignoreHTTPSErrors: true,
    reuseExistingServer: false,
    timeout: 120_000,
    gracefulShutdown: { signal: 'SIGTERM', timeout: 5000 },
    // 密碼與 Token 由子程序繼承；寫在這裡會被 JSON 報告原樣輸出。
    env: { E2E_PORT: port },
  },
})
