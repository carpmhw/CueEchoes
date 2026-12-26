# CueEchoes

自架 [ntfy](https://ntfy.sh) 的管理後台。在瀏覽器查看 ntfy 的狀態、帳號、權限規則與 Token，並在開放後修改。服務直接向 ntfy 發送通知，不經過後台，所以後台停機或升級時通知照常收發。

> [!NOTE]
> 只支援單一實例與單一管理員，並限在內網或 VPN 使用。

## 功能

- **總覽與診斷**：ntfy 是否正常、版本是否相符、哪些操作可用，以及無法使用的原因。
- **帳號與權限**：建立或刪除一般帳號、重設密碼、設定單一主題的規則。儲存前會提醒受哪一條規則影響。
- **服務 Token**：建立、查看用途與最近使用時間、單獨撤銷。完整內容只在建立當次顯示一次。
- **測試通知**：發送固定內容，並確認測試接收端是否收到。
- **操作紀錄**：保存每次修改的操作者、對象、時間與結果，不含密碼與完整 Token。
- **監控指標**：選配，提供 Prometheus 格式，預設關閉。

所有修改功能預設關閉，逐項開放。後台不能修改 ntfy 的管理員帳號。

## 架構

```mermaid
flowchart LR
    瀏覽器 -->|HTTPS| Nginx
    Nginx --> 後台
    瀏覽器 -.->|直接 HTTPS| 後台
    後台 -->|管理 Token| ntfy
    後台 --- 資料[(SQLite)]
    後台 --- 金鑰[(Data Protection 金鑰)]
    服務[各服務] -->|各自的 Token| ntfy
    ntfy --> 手機
```

- 後台是單一容器：ASP.NET Core 提供 API 與 Vue 前端，以非 root 身分執行。
- 帳號、規則、Token 與訊息都以 ntfy 為準。後台只保存管理員帳號、操作紀錄與主題用途。
- 管理 Token 只留在後端。後台不掛載 Docker socket、ntfy 的資料庫或設定檔。

| 目錄 | 內容 |
|---|---|
| `backend/` | ASP.NET Core API 與單元測試 |
| `frontend/` | Vue 前端、單元測試與瀏覽器測試 |
| `tests/contract/` | 對真實 ntfy 與部署檔的測試，全部使用臨時容器 |
| `deploy/` | 後台與 ntfy 的 Compose、Nginx 與 Grafana Alloy 範例、備份腳本 |
| `scripts/verify-lab.sh` | 完整驗收 |

## 部署

需要 Docker 與一個執行中的 ntfy。後台可以直接提供 HTTPS，以 `https://<主機 IP>:8088` 連線，不需要網域或事先準備憑證；也可以放在同一台或其他主機的 Nginx 後面。步驟、憑證輪替、備份與回復都在[部署手冊](deploy/README.md)。

## 開發

需要 .NET 10 SDK 與 Node.js 24。後台只在 HTTPS 下運作，第一次使用先執行 `dotnet dev-certs https`。

```bash
cd backend/CueEchoes.Api
mkdir -p secrets
(umask 077; openssl rand -base64 24 > secrets/admin-password)
dotnet run --urls https://localhost:5443
```

在另一個終端機啟動前端，開啟 <http://localhost:5173>：

```bash
cd frontend
npm ci
npm run dev
```

## 測試

```bash
dotnet test backend/CueEchoes.Api.Tests
npm --prefix frontend test
bash scripts/verify-lab.sh
```

`verify-lab.sh` 從乾淨的複本建置映像，再執行契約、部署與瀏覽器測試。密碼與 Token 都是當場產生，結束或中斷時只清理本次建立的資源。它只接受本機的臨時實例，不會連到既有的 ntfy。結果與遮罩後的診斷在 `artifacts/verify-lab/`。

提交 PR 時會執行單元與契約測試、依賴稽核及映像建置。合併到 `main` 前另外執行 `verify-lab.sh`。

## 版本

| 元件 | 測試過的版本 |
|---|---|
| ntfy | v2.39.0 |
| .NET / ASP.NET Core | 10.0 |
| Node.js | 24（只用於建置） |
| Nginx | 1.30.9 |
| Docker Engine / Compose | 29.10.2 / 5.8.1 |
| Chromium | 160（Playwright 1.66.0） |
| Grafana Alloy / Prometheus | v1.23.0 / v3.17.0（選配） |

> [!IMPORTANT]
> ntfy 的版本與測試過的不同時，後台只提供診斷，不開放修改。升級 ntfy 前先以 `tests/contract` 驗證新版本。

## 已知限制

- 不能變更帳號角色，也不能修改既有 Token 的到期時間。ntfy 的網路 API 不支援，要在 ntfy 主機上以指令處理。
- 由 ntfy 設定檔維護的項目、適用於所有人的規則與含有 `*` 的規則只能查看。
- 沒有修改或重設管理員密碼的功能。
- 工作階段與登入限流只存在記憶體，後台重新啟動後要重新登入。
- 回復後台不會還原 ntfy 的帳號、規則與 Token。
- 測試只涵蓋 x86-64 Linux 與 Chromium。
