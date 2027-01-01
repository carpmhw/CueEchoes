# CueEchoes 專案指引

CueEchoes 是自架 ntfy 的管理後台。ASP.NET Core 同源提供 API 與 Vue 前端。先讀 [README](README.md) 的相關功能；涉及部署、憑證、備份或還原時，再讀 [部署手冊](deploy/README.md)。

## 開始工作

- 用繁體中文回覆、撰寫介面文案與註解。新增或修改函式時，在簽章上方說明意圖或限制；簡單 getter 與測試案例除外。
- 先看 `git status -sb` 與相關差異。保留既有修改，同一檔案混有其他工作時按區塊暫存。提交、推送、發版和部署分別依使用者授權執行。
- 本機有 `openspec/` 時，先用 `openspec list --json` 找進行中的變更，對照主規格與該變更的提案、設計、規格和任務。完成驗證才勾選，依要求同步與封存。
- `openspec/`、`docs/` 和 `artifacts/` 由 Git 忽略。乾淨複本可能沒有這些目錄；不要自行初始化或強制加入版控。可從 README、測試和 CI 核對行為。

## 修改入口與界線

| 要改的內容 | 從哪裡看 |
| --- | --- |
| API 註冊、驗證與中介軟體順序 | `backend/CueEchoes.Api/AdminHost.cs`、`Identity/` |
| ntfy 查詢、能力判定與寫入 | `backend/CueEchoes.Api/Ntfy/`，先看 `ChangeService.cs` |
| 本機稽核與主題目錄 | `backend/CueEchoes.Api/Audit/`、`backend/CueEchoes.Api/Topics/` |
| Vue 頁面與共用狀態 | `frontend/src/pages/`、`components/`、`session.ts`、`workspace.ts` |
| 通知範例 | `examples/notifications/`（前端、後台參考模板與契約共用），改完執行 `node examples/notifications/check.ts` |
| 部署與驗收 | `Dockerfile`、`deploy/`、`tests/contract/`、`scripts/verify-lab.sh` |

- 後台管理員與 ntfy 帳號分開，ntfy 離線時仍需能登入。帳號、ACL、Token 與訊息以 ntfy 為準；主題登錄與 Token 備註只寫本機 SQLite，不改上游權限。
- 登入後的前端請求沿用 `frontend/src/session.ts` 的 `request`。保留 Cookie 工作階段與寫入防偽檢查；401 後清除舊權杖，重新登入前取得匿名權杖，不重播原操作。
- 帳號、ACL 和 Token 變更沿用 `ChangeService`。先核對部署開關、上游能力與目標現況，留下待處理稽核後只送一次。逾時或無法確認時保留追蹤碼供核對，禁止自動重送。
- 管理 Token 只留後端。新建的服務 Token 明文只在建立當次顯示，離頁或失效後丟棄晚到結果。密碼、Token、Cookie 與私鑰不得進入日誌、稽核、截圖、測試報告或版控。唯一例外是首次設定碼：沒有管理員時在啟動日誌列出一行，其他地方與測試報告都不得出現。代理日誌不可記錄稽核查詢參數或來源網址。
- 上游讀取失敗時區分「無法取得」、空清單與上次成功資料。歷史值和時間必須來自同一次觀測。

## 開發與驗證

以下指令從儲存庫根目錄執行。使用 `global.json` 指定的 .NET SDK、Node.js 24 與 npm。首次安裝執行 `npm --prefix frontend ci`。保留 `frontend/package-lock.json` 與各專案的 `packages.lock.json`；只有依賴變動時才更新對應鎖檔。

| 改動範圍 | 驗證指令 |
| --- | --- |
| 後端 | `dotnet test backend/CueEchoes.Api.Tests` |
| 前端 | `npm --prefix frontend test`、`npm --prefix frontend run build` |
| 瀏覽器互動 | 建置前端後執行 `npm --prefix frontend run e2e`；首次先在 `frontend/` 執行 `npx playwright install chromium` |
| ntfy 契約（需 Docker） | `dotnet test tests/contract --filter 'Category!=Deployment'` |
| 部署、映像或合併至 `main` 前 | `bash scripts/verify-lab.sh`，另跑前後端單元測試 |
| 本機 OpenSpec 變更 | `openspec validate --all --strict` |

- 修復錯誤先補可重現的測試，再實作並重跑。變更 API 時同步核對後端測試、前端型別與 `frontend/src/testing/fakeServer.ts`。介面操作涵蓋鍵盤、焦點、桌面與 320px 窄螢幕。
- Vite 建置會清空並重建 `backend/CueEchoes.Api/wwwroot/`，直接修改 `frontend/src/`。本機開發時 `/api` 預設代理到 `https://localhost:5443`，可用 `API_URL` 指向隔離的測試後台。
- 測試只使用臨時實例、假資料與當次產生的憑證。禁止連線既有 ntfy、掛載正式資料卷或清理其他專案資源。監控埠不得對外發布或經代理轉送。
- 完整驗收會覆蓋 `artifacts/verify-lab/`。重跑前先保留失敗報告；遇 `ERR_NETWORK_CHANGED`，在穩定網路從頭重跑。只以同次映像的契約、部署及瀏覽器結果判定，列出略過原因與未驗證項目。

## 發布

以 [CI](.github/workflows/ci.yml) 和 [映像發布流程](.github/workflows/publish.yml) 為準。合併至 `main` 產生 `sha-<提交前七碼>` 映像；通過來源檢查的 `vX.Y.Z` 正式標籤才更新 `latest`。不要重跑舊版發布工作，以免 `latest` 回退。發布映像不會自動部署。
