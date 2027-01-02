import { fileURLToPath } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vitest/config'

export default defineConfig({
  plugins: [vue(), tailwindcss()],
  resolve: { alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) } },
  // 直接輸出到後端的靜態目錄，dotnet publish 會一併帶走，執行時不需要 Node。
  // 維持單一檔案：升級後仍開著的舊分頁不會因為分檔改名而載入失敗。
  build: { outDir: '../backend/CueEchoes.Api/wwwroot', emptyOutDir: true, chunkSizeWarningLimit: 600 },
  // 開發時由 Vite 提供頁面，API 轉給本機後端；開發憑證為自簽，因此不驗證。
  // 通知範例放在前端目錄之外，開發伺服器要另外放行。
  server: { fs: { allow: ['.', '../examples/notifications'] }, proxy: { '/api': { target: process.env.API_URL ?? 'https://localhost:5443', secure: false } } },
  test: { environment: 'jsdom', include: ['src/**/*.test.ts'] },
})
