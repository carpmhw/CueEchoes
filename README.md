<div align="center">

<img src="frontend/public/favicon.svg" alt="" width="72" height="72">

# CueEchoes

[![CI](https://github.com/carpmhw/CueEchoes/actions/workflows/ci.yml/badge.svg?event=pull_request)](https://github.com/carpmhw/CueEchoes/actions/workflows/ci.yml)
[![ntfy v2.41.0](https://img.shields.io/badge/ntfy-v2.41.0-317f6f?style=flat&logo=ntfy&logoColor=white)](#版本)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat&logo=dotnet&logoColor=white)](#版本)
[![Vue 3](https://img.shields.io/badge/Vue-3-4fc08d?style=flat&logo=vuedotjs&logoColor=white)](#架構)
[![License Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue?style=flat)](LICENSE)

[部署](#部署) • [功能](#功能) • [架構](#架構) • [開發](#開發) • [測試](#測試) • [版本](#版本) • [已知限制](#已知限制)

</div>

CueEchoes 是自架 [ntfy](https://ntfy.sh) 的管理後台，供一位管理員在內網或 VPN 管理單一實例。各服務直接向 ntfy 發送通知，後台停機或升級不影響收發；只有選配的 [Cloudflare Webhook 轉送](#cloudflare-webhook-轉送)依賴後台。

## 部署

| 方式 | 適用情境 | 建立與保存 ntfy 管理 Token |
|---|---|---|
| [Docker Compose](deploy/README.md#安裝) | 在主機用命令列部署，可搭配 [Nginx](deploy/README.md#部署手冊) | [一般部署](deploy/README.md#建立-ntfy-管理-token) |
| [Portainer](deploy/portainer/README.md) | 在 Web editor 建立 Stack，主機免下載儲存庫 | [Portainer](deploy/portainer/README.md#5-連接-ntfy) |

新安裝預設直接使用 HTTPS，無須網域或 Nginx。將 `CUEECHOES_BIND` 和 `CUEECHOES_ADDRESS` 設為主機內網 IPv4，填妥 ntfy 網路與位址。VPN 網段若不在預設範圍，請[設定允許來源](deploy/README.md#直接-https)。

啟動後開啟 `https://<主機 IP>:8088`。**先比對瀏覽器與主機日誌的 SHA-256 憑證指紋**，一致後才輸入最新的一次性設定碼，建立後台管理員。ntfy 管理 Token 可稍後補上。

已有部署請[保留原 `.env` 升級](deploy/README.md#升級)。[切換連線方式](deploy/README.md#切換連線方式)、[備份](deploy/README.md#備份)與[回復](deploy/README.md#升級失敗時回復)各有獨立步驟。Portainer 請用 [Stack 維運指令](deploy/portainer/README.md#維運)。

## 功能

ntfy 寫入與測試通知預設關閉，需[逐項開放](deploy/README.md#開放修改功能)。ntfy 離線時仍可登入、修改後台密碼、管理主題目錄、編輯模板草稿及查看操作紀錄。可另啟用[內網監控](deploy/README.md#監控)，禁止對外發布或代理監控埠。

| 頁面 | 用途 |
|---|---|
| 總覽 | 查看待核對事件、近 24 小時失敗數、主題數、最近操作、版本、憑證與功能限制。按「檢查到期」才查詢 30 天內到期的 Token |
| 帳號 | 建立或刪除一般帳號、重設密碼、設定或移除單一主題規則、管理服務 Token。新增規則時可選入已登錄的主題 |
| 通知模板 | 離線編輯 ntfy 訊息模板的草稿，檢查 YAML、預覽、比對與回復修訂，匯入匯出 `.yml`。由管理員安裝到 ntfy 後再試送 |
| 通知範例 | 查看 Proxmox VE、Grafana、Synology、UPS、GitHub、Alertmanager 與 Cloudflare 的合成事件、必要欄位、預期結果與服務設定，可帶到模板編輯或測試通知 |
| 權限檢查 | 依帳號（含匿名）查主題，或用 `/permissions?topic=nas` 反查帳號。可模擬一條精確規則的變更，不會儲存或試發 |
| 主題與規則 | 登錄用途、服務、環境、標籤與預期收發帳號，核對登錄與同名精確規則的差異 |
| Token | 查詢一般帳號的 Token，篩選 7、14、30 天內到期的項目，例如 `/tokens?days=30`。部分查詢失敗時只統計成功的帳號 |
| 測試通知 | [設定收發帳號](deploy/README.md#開放修改功能)、核對權限與換發專用憑證，向允許主題發送基本、自訂或命名模板通知並確認收件 |
| Webhook 轉送 | 查看 Cloudflare 轉送的部署狀態、拒絕次數與投遞紀錄，暫停或恢復轉送。[預設關閉](deploy/cloudflare-relay.md) |
| 操作紀錄 | 依台北日期、帳號、主題、動作、結果或追蹤碼查詢、核對及匯出 |
| 設定 | 查看最近成功登入時間、更換管理員密碼。改密後所有裝置須重新登入 |

模板測試開放後，在「測試通知」選擇內建模板，或從「自訂模板設定」登錄已安裝的名稱。請只使用合成 JSON。載入、編輯、重設與預覽不連線到 ntfy。已核對的 v2.41.0 固定範例會顯示本機預估，其他輸入只顯示摘要。確認發送會通知訂閱者；同名檔案可能改寫輸出，請以 ntfy 實際結果為準。收件以主題和訊息 ID 核對，手機仍需人工確認。

模板試送也能選填 Markdown 與圖示，規則和自訂通知相同，只套用到當次。後台以 `X-Markdown`、`X-Icon` 標頭送出，不改動事件 JSON；ntfy v2.41.0 會忽略寫在模板或事件裡的同名欄位。正式服務要自行加上標頭，做法與動態內容的限制見[通知範例說明](examples/notifications/README.md#markdown-與圖示)。

按 `Ctrl+K`（macOS：`⌘K`）搜尋頁面、帳號與登錄主題。清單條件保留至登出、工作階段失效或重新載入。

### 權限與主題

目錄只記錄用途，無法列出所有使用中的主題。預期帳號不代表實際訂閱或授權。缺少精確規則時，萬用規則、所有人的規則或預設權限仍可能生效。請查看「現況判斷依據」與觀測時間；資料不完整或無法判定時顯示「未知」。

登錄主題時，補充資料預設收合，展開後可選入對該主題有專屬規則的帳號：能發布的列在預期發送，能讀取的列在預期訂閱。選入只代填表單，登錄不會改動權限，之後規則變動也不會改動登錄。

在「測試通知」選擇自動建立或使用兩個現有一般帳號。先預覽帳號、精確權限與專用 Token 的變更，確認後再逐一發送驗證通知。所有主題驗證成功才可啟用；手機是否顯示仍需人工確認。既有檔案設定會沿用到明確切換為止。

若操作中斷，重新開啟「測試通知」查看進度，依追蹤碼到「操作紀錄」核對。取消只放棄候選設定。已建立的帳號、規則與 Token 仍留在 ntfy；請比對帳號、時間、用途和遮罩，確定沒有其他服務使用後再個別撤銷。

基本測試依測試碼核對收件。開放自訂通知後，可先預覽，再確認發送；訂閱者可能收到通知，請勿填入機密。後台以 ntfy 訊息識別碼核對自訂收件，手機需另外確認。斷線時請先查「操作紀錄」，避免重送。基本與自訂分別用 `message.publish`、`message.publish.custom` 篩選，追蹤碼可查結果。稽核只記格式與有無圖示，不保存通知內容或圖示網址；升級前的紀錄與基本測試沒有這兩項資料。實際發送與候選驗證合計每位管理員 60 秒最多 5 次，預覽不計次。

自訂通知預設為純文字、沒有圖示，兩項可分別開啟：

- **Markdown**：只套用到本文，標題與標籤維持原文。編輯區提供粗體、清單、行內程式碼與連結按鈕；寬螢幕並排顯示原文與預覽，窄螢幕以頁籤切換。ntfy 官方文件列出 Android App 與網頁版支援，其他裝置可能直接顯示符號，第一行請直接寫出事件與結果。
- **圖示網址**：限 `https://` 開頭的完整網址，不可包含帳號密碼、空白、控制字元或反斜線。請使用 PNG 或 JPEG 的直接連結，手機也要能連線。ntfy 官方文件只列出 Android App 支援圖示，網頁版的訊息清單不會顯示。後台不會下載或檢查圖片；網址會隨通知送給所有訂閱者，請勿填入含有憑證的網址。

編輯時的預覽只在瀏覽器內計算，不連線到 ntfy，也不能代替「預覽通知」與確認。預覽支援強調、標題、清單、引用、分隔線、程式碼與 `http`／`https` 連結；HTML 顯示為文字，內文圖片只顯示替代文字。圖示要按「載入圖示」才由瀏覽器讀取，不傳送來源網址，但圖片主機仍會看到這台裝置的連線；改過網址要再按一次。**手機與系統通知欄的樣式可能不同，請以實機為準。**

### 通知模板

草稿只存在後台 SQLite 與備份，不會改變 ntfy。每次儲存都建立新修訂，回復也會建立新修訂並保留歷史。兩個視窗同時編輯時，較舊的一方不會覆寫，輸入仍留在畫面上。請勿在模板或說明填入憑證。

| 項目 | 支援範圍 |
|---|---|
| 檔案 | 單份 UTF-8 YAML，最多 32 KiB。只收 `title`、`message`、`priority` 的字串，至少要有標題或本文。未加引號的整數優先度 1–5 會補上引號；標籤、錨點、別名、重複鍵與多文件都會拒絕；`markdown` 與 `icon` 也會拒絕，因為 ntfy 只從標頭讀取 |
| 本機預覽 | 純文字、`{{ .a.b }}`，以及 `if`／`else if`／`else`／`end` 搭配 `eq .a "文字"`。上限為 512 個節點、16 層條件、輸出 32 KiB、100 毫秒 |
| 其他 Go／Sprig 語法 | 可原樣儲存與匯出，顯示「本機無法完整預覽」 |

範例 JSON 只用於當次預覽，不會儲存，離頁後清除。預覽不連線到 ntfy，輸出一律是純文字。

匯出後由管理員[安裝到 ntfy](deploy/README.md#安裝通知模板)，再記錄已安裝的修訂並試送。「最近一次實測成功」只屬於當時記錄的修訂；改過草稿、重新記錄安裝或解除對應後會回到「尚未驗證」，舊結果留在版本紀錄。權限、限流或連線問題不會改變實測結果。後台讀不到 ntfy 的檔案，不能保證內容相同。封存不會刪除 ntfy 的檔案，也不會停用使用中的服務。

`github`、`grafana`、`alertmanager` 參考模板取自 [ntfy v2.41.0](https://github.com/binwiederhier/ntfy/tree/v2.41.0/server/templates)（Apache-2.0），`ce-proxmox` 與 `ce-cloudflare` 是專案範例：前者需由發送端提供 `title`、`message` 與 `severity`，後者使用 `text` 與選填的 `policy_name`，含有本機無法預覽的 `with`。

### 通知範例

載入、下載與複製都不會發送通知，也不會呼叫後台。「到通知模板編輯」會開啟尚未儲存的草稿；「到測試通知試送」只帶入資料，仍要選主題、預覽並確認。

每個來源都附一筆反例。資料缺少必要欄位、`alerts` 是空的或事件不支援時，會在送出前標示「與範例不相容」。JSON 寫錯時則指出行列。這些是範例的規則，不代表 ntfy 也會拒絕。

有效範例都在隔離的 ntfy v2.41.0 以專用唯寫 Token 直送並確認收件，**沒有接過真實的 PVE、NAS、UPS、Cloudflare 或其他服務**。各來源的設定與驗證層級見[範例說明](examples/notifications/README.md)，接上正式服務見[部署手冊](deploy/README.md#接上正式服務)。

### Cloudflare Webhook 轉送

Cloudflare Notifications 不能加上 `Authorization` 標頭，因此由後台代為驗證與發送。選配功能，預設不監聽，也不需要額外的憑證。

- 使用獨立的埠（8081），只接受 `POST /v1/webhooks/cloudflare`，以 `cf-webhook-auth` 驗證。管理頁面與 API 不會出現在這個埠。
- 只送到部署指定的一個主題，使用專用的唯寫 Token。事件不能改變主題、優先度、網址或附件。
- 首次啟用、還原備份或以唯讀方式啟動後都是暫停，[核對專用身分與 ntfy 的訊息上限](deploy/cloudflare-relay.md#6-恢復前核對)後再手動恢復。
- 每個事件只送一次，不排隊也不重送。**後台、Tunnel 或 ntfy 停機時通知會中斷，不會補送，請保留電子郵件通知。**
- 紀錄不含通知內容。「已接受」只代表 ntfy 收下，手機需另外確認。

| 來源 | 後台停機時 | 結果在哪裡看 |
|---|---|---|
| 直接向 ntfy 發送的服務 | 不受影響 | 各服務與 ntfy |
| 經由轉送的 Cloudflare | 中斷，不會補送 | 「Webhook 轉送」的追蹤碼與 ntfy 訊息 ID |

轉送以隔離的 ntfy v2.41.0 和模擬事件測試，**沒有收過真實的 Cloudflare 事件**。準備、上線、排查與回復見[上線手冊](deploy/cloudflare-relay.md)。

### Token 換發

1. 同時開放建立與撤銷，在帳號的 Token 頁按「換發」。先建立新 Token，舊的仍有效。已達 60 枚上限時，先撤銷不再使用的 Token。
2. **明文只顯示一次。** 保存後更新使用端，實際確認收發。「最近使用」可能只是建立時間。
3. 確認服務正常後再撤銷舊 Token。若已外洩，立即撤銷。

離頁會丟棄晚到的明文。結果不明時先核對清單與操作紀錄；已建立但未保存的 Token，確認用途與遮罩後再撤銷重建。後台不會自動提醒、換發或撤銷。

主題登錄與 Token 備註以純文字存入本機 SQLite 和備份，請勿填入秘密。備註最多 256 字，換發不會沿用；若要刪除，請在撤銷前清空並儲存。

### 核對操作結果

逾時後請先查證，勿直接重送。待核對清單包含結果未知或已處理滿 60 秒仍無結果的未核對事件。核對結論只能記錄一次，原始結果與保留期限不變。

紀錄預設保留 90 天（`Audit__RetentionDays`：1–3650）。CSV／JSON 依目前條件跨頁匯出，最多 5,000 筆。附件含帳號與主題，須自行保管及刪除。

## 架構

```mermaid
flowchart LR
    瀏覽器 -->|HTTPS| 後台
    瀏覽器 -.->|HTTPS| Nginx
    Nginx -.-> 後台
    後台 -->|管理 Token| ntfy
    後台 --- 資料[(SQLite)]
    後台 --- 金鑰[(Data Protection 金鑰)]
    服務[各服務] -->|各自的 Token| ntfy
    Cloudflare -.->|選配，Tunnel| 轉送[後台的 8081 埠]
    轉送 -.->|專用唯寫 Token| ntfy
    ntfy --> 手機
```

ASP.NET Core 在單一非 root 容器提供 API 與 Vue 前端。管理 Token 只留在後端，不掛載 Docker socket、ntfy 資料庫或設定檔。帳號、規則、Token 與訊息以 ntfy 為準，回復後台不會還原這些資料。

## 開發

使用 [global.json](global.json) 指定的 .NET 10 SDK 與 Node.js 24。在專案根目錄開兩個終端機：

```bash
dotnet dev-certs https
dotnet run --project backend/CueEchoes.Api --urls https://localhost:5443
```

```bash
npm --prefix frontend ci
npm --prefix frontend run dev
```

開啟 <http://localhost:5173>，首次使用時輸入後端終端機的設定碼。Vite 將 `/api` 轉送至後端，可用 `API_URL` 指定其他測試後台。

要連接隔離的測試 ntfy，將管理 Token 存入 `backend/CueEchoes.Api/secrets/ntfy-token`，再以實際測試埠啟動後端：

```bash
Ntfy__Url=http://127.0.0.1:5183 dotnet run --project backend/CueEchoes.Api --urls https://localhost:5443
```

## 測試

```bash
node examples/notifications/check.ts  # 離線檢查通知範例
dotnet test backend/CueEchoes.Api.Tests
npm --prefix frontend test
npm --prefix frontend run build
bash scripts/verify-lab.sh  # 需 Docker，另跑契約、部署與瀏覽器測試
```

[PR 檢查](.github/workflows/ci.yml)涵蓋單元測試、非部署契約測試、依賴稽核與建置。合併至 `main` 前另跑完整驗收。腳本複製工作目錄中未被忽略的檔案，建置同一份映像供臨時實例驗收。

重跑會覆蓋 `artifacts/verify-lab/`，請先保存失敗報告，查閱 `logs/` 與 `e2e/report.json`。遇 `ERR_NETWORK_CHANGED` 時，在穩定網路從頭重跑。

### 發佈正式版本

[發佈流程](.github/workflows/publish.yml)將 `linux/amd64` 映像推至 `ghcr.io/carpmhw/cueechoes`，不會自動部署。

- `main` 更新：只發佈 `sha-<提交前七碼>`。
- 正式版：在 GitHub Releases 選 `main` 的合併提交，建立 `vX.Y.Z` 標籤並說明升級注意事項。通過來源檢查後才發佈同名映像並更新 `latest`。

修正、新功能、不相容變更分別遞增修訂版、次版、主版。請勿移動已發佈的標籤或重跑舊版工作，以免 `latest` 回退。

## 版本

| 元件 | 測試過的版本 |
|---|---|
| ntfy | v2.41.0 |
| .NET / ASP.NET Core | 10.0 |
| Node.js | 24（開發、建置與測試） |
| Nginx | 1.30.9 |
| Docker Engine / Compose | 29.10.2 / 5.8.1 |
| Chromium | 161（Playwright 1.66.1） |
| Grafana Alloy / Prometheus | v1.23.0 / v3.17.0（選配） |

## 已知限制

- ntfy 版本未通過驗證時，停用上游修改。請依[升級 ntfy](deploy/README.md#升級-ntfy) 使用測試過的版本；其他版本須先用 `tests/contract` 驗證。
- 後台無法變更角色、修改 ntfy 管理員或延長既有 Token 效期。設定檔管理的項目、所有人的規則與萬用規則只能查看。
- 工作階段與登入限流只存在記憶體，重啟後須重新登入。忘記密碼須停機備份並離線復原（[Compose](deploy/README.md#忘記管理員密碼)／[Portainer](deploy/portainer/README.md#忘記管理員密碼)）。
- 直接 HTTPS 僅支援 IPv4 與非 rootless Docker。測試環境為 x86-64 Linux 與 Chromium。
