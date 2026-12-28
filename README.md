<div align="center">

<img src="frontend/public/favicon.svg" alt="" width="72" height="72">

# CueEchoes

[![CI](https://github.com/carpmhw/CueEchoes/actions/workflows/ci.yml/badge.svg?event=pull_request)](https://github.com/carpmhw/CueEchoes/actions/workflows/ci.yml)
[![ntfy v2.39.0](https://img.shields.io/badge/ntfy-v2.39.0-317f6f?style=flat&logo=ntfy&logoColor=white)](#版本)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat&logo=dotnet&logoColor=white)](#版本)
[![Vue 3](https://img.shields.io/badge/Vue-3-4fc08d?style=flat&logo=vuedotjs&logoColor=white)](#架構)
[![License Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue?style=flat)](LICENSE)

[功能](#功能) • [架構](#架構) • [部署](#部署) • [開發](#開發) • [測試](#測試) • [版本](#版本) • [已知限制](#已知限制)

</div>

自架 [ntfy](https://ntfy.sh) 的管理後台。在瀏覽器查看 ntfy 的狀態、帳號、權限規則與 Token，並在開放後修改。服務直接向 ntfy 發送通知，不經過後台，所以後台停機或升級時通知照常收發。

> [!NOTE]
> 只支援單一實例與單一管理員，並限在內網或 VPN 使用。

## 功能

- **總覽與診斷**：先列出需要處理的事，再顯示 ntfy 是否正常、版本是否相符、哪些操作可用，以及無法使用的原因。
  - 待核對總數、近 24 小時失敗數、已登錄主題數與最近五筆操作只取自後台自己的資料，ntfy 離線時仍可查看。本機摘要、ntfy 狀態與可用操作分開讀取，其中一項失敗不影響其他項目。數字讀不到時顯示「無法取得」並附上先前的時間，不會以零代替；可用操作讀不到時不沿用舊清單。
  - 「檢查到期」按下後才逐一查詢每個帳號，統計 30 天內到期且尚未過期的 Token。部分帳號失敗時會列出沒有查到的帳號。
  - 「快速入口」只前往帳號、Token 與測試通知頁，並提示目前的限制，不會直接執行。
  - 「維運資訊」顯示後台版本與後台憑證檔的到期日。發佈的映像已內含版本；[從原始碼建置](deploy/README.md#從原始碼建置)時要自行指定，沒有指定時顯示「無法辨識」。憑證由代理提供時請在主機查核；後台讀不到備份，請依[備份](deploy/README.md#備份)一節核對。
- **導覽與搜尋**：側欄可以收合，瀏覽器會記得這個選擇；窄螢幕改用「選單」。按「搜尋」或 Ctrl+K（macOS 為 ⌘K）可以前往頁面、帳號與已登錄的主題。
  - 不分大小寫比對名稱，每組最多列出十筆。每次開啟才讀取一次帳號與主題，ntfy 離線時仍可搜尋頁面與主題。
  - 只搜尋名稱，不包含密碼、Token、操作紀錄或表單內容，也不會執行任何操作。正在輸入文字或已開啟其他對話框時，快捷鍵沒有作用。
  - 帳號與主題清單可以按名稱排序，每頁 10、25 或 50 筆。各頁的條件在這次登入期間保留，登出、逾時、改密或重新載入網頁後清除；從連結帶來的條件優先。
  - 時間預設顯示完整時間與時區，可切換為相對時間（依瀏覽器的時鐘換算）。帳號、主題與追蹤碼旁有「複製」，瀏覽器不允許時會列出文字供手動選取。
  - 表單修改後還沒送出就切頁或關閉，會先詢問是否捨棄。切換 Token 的到期篩選時也會詢問，因為備註表單會跟著收起。登出與工作階段失效不會詢問，內容也不會保留。直接關閉分頁或重新載入網頁時不會詢問。
- **管理員密碼**：在「設定」查看最近成功登入時間與時區、驗證現用密碼並更換密碼。成功後所有裝置都要重新登入。ntfy 離線或唯讀時仍可使用。
- **帳號與權限**：建立或刪除一般帳號、重設密碼、設定單一主題的規則。儲存前會提醒受哪一條規則影響。
- **權限檢查**：選帳號（含匿名）查看已知主題，或選主題反查所有帳號與匿名使用者。例如開啟 `/permissions?topic=nas`，可直接反查 `nas`。主題清單合併本機登錄和精確規則，不展開萬用樣式，無法列出所有使用中的主題。
  - 展開「現況判斷依據」可查看規則來源與優先順序。所有人、萬用或預設授權可能涵蓋更多帳號或主題；請區分生效和候選提醒。精確拒絕也可能被萬用規則覆蓋。
  - 判斷以畫面標示的觀測時間為準。版本未驗證、資料缺漏、只能取得舊值或無法確定優先順序時顯示「未知」。重新整理可更新資料。允許讀取或發布不保證憑證有效或通知送達。
  - 即使關閉寫入，也能為未受保護的一般帳號模擬新增、替換或移除一條精確規則。例如 `ups` 對 `nas` 有專屬拒絕，移除後若由所有人的唯讀規則接手，讀取會從拒絕變成允許，發布仍拒絕。模擬不會儲存、試發或訂閱；取消、切換查詢、重新整理或登出就會清除。實際修改請到「帳號」頁。
- **主題目錄**：在「主題與規則」登錄主題的用途，另可選填服務名稱、分類、標籤、環境、重要度、發送帳號與訂閱帳號，並搜尋所有欄位。ntfy 離線時也能查看、修改與復原。
  - 只存在後台資料庫，不會改動 ntfy。發送與訂閱帳號是自行記下的預期用途，不代表帳號存在、實際訂閱或已獲授權；帳號更名或刪除後，註記不會跟著變更。
  - 「登錄與規則核對」以區分大小寫的完整名稱，雙向列出有具名規則但未登錄，以及已登錄但沒有同名精確規則的主題。
    - 缺少精確規則不等於沒有權限：所有人的規則、萬用規則或預設權限仍可能允許收發。反過來，有同名規則也可能是拒絕。請從每一項的「檢查權限」查看實際判斷，後台不會自動登錄或修改規則。
    - 登錄或規則仍在讀取、讀取失敗、規則只有舊值或不完整，或 ntfy 的版本未經驗證時，會暫停核對並說明原因，不代表沒有差異。
  - 登錄總數只計算本機的登錄，不受搜尋、規則數量或 ntfy 斷線影響，也不是使用中的主題數。
  - 新增與復原遇到同名登錄時會保留現有資料。若寫入成功但清單未更新，請按「重新整理」核對，無須重送。
  - 例如選擇環境 `prod`、服務 `mail`，再搜尋「通知」，只列出三項都符合的登錄。搜尋保留詞間空白；按「清除條件」可回到完整清單。
  - 內容以純文字保存，也會進入備份，不要填入密碼或 Token。
  - 升級會為既有的登錄補上空白欄位，原本的用途與 Token 備註不變。升級前先[備份](deploy/README.md#升級)。要退回舊版時須還原升級前的備份，備份後新增或修改的登錄會遺失，請先保存升級後的資料再人工核對。
- **服務 Token**：建立（可設定期限）、查看用途與最近使用時間、單獨撤銷。完整內容只在建立當次顯示一次。
- **Token 換發**：在帳號的 Token 頁選擇舊的那一枚，按「換發」後依序進行。需要同時開放建立與撤銷。
  1. 建立新的 Token。這一步不撤銷舊的，也不延長效期；請先核對到期時間。已有 60 枚時要先自行撤銷不需要的。
  2. 保存只顯示一次的明文，填入實際使用的服務，確認可以正常收發。後台無法代為確認，「最近使用」時間與測試通知也不能代替。
  3. 勾選已確認，再另外確認撤銷舊的 Token。

  建立結果未知或中途離頁時，引導會停止，晚到的明文會被丟棄。請先核對清單與操作紀錄，不要直接重做；若已建立卻未保存，確認用途與遮罩後單獨撤銷該枚，再重新建立。Token 外洩時不必換發，直接按「撤銷」。
- **Token 到期查詢**：「Token」頁列出所有一般帳號的 Token，可篩選 7、14、30 天內到期的項目，也能直接開啟 `/tokens?days=30`。
  - 只在開啟或重新整理時查詢，必須進站查看。後台不會排程、不會對外發送提醒，也不會自動換發或撤銷。
  - 天數以查詢時間起算，每天 24 小時；已到期與不到期的不計入。部分帳號查詢失敗時會列出原因，數量只包含成功的帳號。
  - 每個帳號依序查詢，各最多等 5 秒。ntfy 沒有回應且帳號很多時，可能先超過 Nginx 的等待時間（範例為 60 秒）而整頁失敗，請先排除 ntfy 的問題。
  - 「最近使用」可能是建立時間，因為 ntfy 建立 Token 時也會寫入。請向使用端確認，不要只憑這個時間判斷是否停用。
- **Token 備註**：在「Token」頁為每一枚加上本機備註，最多 256 字，不會改動 ntfy 的用途。不要填入密碼或 Token。
  - 備註以純文字存在後台資料庫，也會進入備份。清空後儲存即可刪除，但既有的備份仍留有舊內容。
  - Token 從 ntfy 消失後（撤銷，或到期後被 ntfy 清除），備註不再顯示，但仍留在資料庫。不想保留時，請在撤銷前先清空。換發的新 Token 不會沿用舊備註。
  - 升級會新增備註資料表，既有的帳號、操作紀錄、核對結論與主題用途不變。還原升級前的備份時，之後新增的備註與其他本機異動都會遺失，ntfy 上已建立或撤銷的 Token 則不會復原。
- **測試通知**：發送固定內容，並確認測試接收端是否收到。
- **操作紀錄**：依台北日期（含起訖日）、操作者或目標帳號、主題、動作、原始結果與追蹤碼交集查詢。從開始時間起預設保留 90 天（`Audit__RetentionDays`：1–3650 天）。
  - `unresolved=true` 只列出未核對的未知結果及開始已滿 60 秒仍未寫回結果的事件。`outcome=pending` 可立即查閱處理中的事件。逾時不表示失敗，請先查證，勿重送。
  - 詳情可另存一次「已生效」或「未生效」，不可覆寫，原始結果仍保留。無法判斷時請取消。核對不會重送，也不延長保留期。
  - CSV／JSON 依下載當下已套用條件跨頁匯出，最多 5,000 筆，超量請縮小範圍。附件省略 Token 摘要，仍含帳號與主題，請自行安全保管及刪除；保留期清理不涵蓋附件。反向代理請避免記錄查詢字串。
  - 升級前停機備份本地資料。回退時先停寫並備份新庫，再還原相符的舊版與升級前備份；備份後的本地變更將遺失，請先核對差異，不要重送 ntfy 操作。
- **監控指標**：選配，以獨立的埠提供 Prometheus 格式，預設關閉。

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
- 帳號、規則、Token 與訊息都以 ntfy 為準。後台只保存管理員帳號、操作紀錄、主題目錄與 Token 備註。
- 管理 Token 只留在後端。後台不掛載 Docker socket、ntfy 的資料庫或設定檔。

| 目錄 | 內容 |
|---|---|
| `backend/` | ASP.NET Core API 與單元測試 |
| `frontend/` | Vue 前端、單元測試與瀏覽器測試 |
| `tests/contract/` | 對真實 ntfy 與部署檔的測試，全部使用臨時容器 |
| `deploy/` | 後台與 ntfy 的 Compose、Nginx 與 Grafana Alloy 範例、備份腳本 |
| `scripts/verify-lab.sh` | 完整驗收 |

## 部署

需要 Docker Engine 28 以上、Compose 2.33.1 以上，以及一個執行中的 ntfy。還沒有 ntfy 時，可以用 [`deploy/compose.ntfy.yaml`](deploy/compose.ntfy.yaml) 建立，再自行加入管理員帳號。

先選擇連線方式：

| 情況 | 連線方式 |
|---|---|
| 沒有 Nginx、網域或憑證 | [直接 HTTPS](deploy/README.md#直接-https)，開啟 `https://<主機 IP>:8088` |
| Nginx 在同一台主機 | [Nginx 連到 `127.0.0.1:8088`](deploy/README.md#同一台主機的-nginx)（預設） |
| Nginx 在其他主機 | [Nginx 以 HTTPS 連到後台](deploy/README.md#其他主機的-nginx) |
| Nginx 在容器內 | [經由共用的容器網路](deploy/README.md#nginx-也在容器內) |

再依[部署手冊](deploy/README.md)操作：

- [安裝](deploy/README.md#安裝)
- [開放修改功能](deploy/README.md#開放修改功能)
- [更換憑證](deploy/README.md#更換憑證)
- [備份](deploy/README.md#備份)、[升級](deploy/README.md#升級)與[回復](deploy/README.md#升級失敗時回復)

常用設定列在 [`deploy/.env.example`](deploy/.env.example)。要啟用監控時，另外加入 `Metrics__Listen`（例如 `0.0.0.0:9464`）與 `Metrics__AllowedSources__0`（收集端的位址），收集端可參考 [Grafana Alloy 範例](deploy/monitoring/cueechoes.alloy)。

> [!WARNING]
> 不要把監控埠發布到主機，也不要交給 Nginx 轉送。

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

以 `secrets/admin-password` 的密碼登入。密碼檔只在第一次啟動時使用。

沒有設定 ntfy 時仍可登入，但只會顯示診斷。要連到測試用的 ntfy，把管理員 Token 存成 `secrets/ntfy-token`，再指定位址與要開放的操作：

```bash
Ntfy__Url=http://127.0.0.1:<埠號> Writes__CreateUser=true dotnet run --urls https://localhost:5443
```

## 測試

```bash
dotnet test backend/CueEchoes.Api.Tests   # 後端單元測試
npm --prefix frontend test                # 前端單元測試，先執行過 npm ci
bash scripts/verify-lab.sh                # 完整驗收，需要 Docker，不含上面兩項
```

`verify-lab.sh` 從乾淨的複本建置映像，再執行契約、部署與瀏覽器測試。密碼與 Token 都是當場產生，結束或中斷時只清理本次建立的資源。它只接受本機的臨時實例，不會連到既有的 ntfy。結果與遮罩後的診斷在 `artifacts/verify-lab/`。

請使用網路穩定的獨立執行環境，保留 Docker 與本機測試服務的連線，期間避免切換 VPN 或重建其他容器網路。若出現 `ERR_NETWORK_CHANGED` 或任一步驟失敗，先將 `artifacts/verify-lab/` 移到另一個目錄保存（下次執行會覆蓋），依 `logs/` 與 `e2e/report.json` 查核原因。桌面已有側欄，因此會略過手機選單案例，理由列在報告的 `annotations`。局部重跑與本機建置只供診斷，修正後須從頭執行完整腳本，以同次映像的結果判定。

提交 PR 時會執行單元與契約測試、依賴稽核及映像建置。合併到 `main` 前另外執行 `verify-lab.sh`。

合併到 `main` 後會建置 `linux/amd64` 映像，發佈到 `ghcr.io/carpmhw/cueechoes`，不會自動部署。`latest` 是最新版本，`sha-<提交代號>` 是該次合併的版本，可用來[固定版本](deploy/README.md#固定版本)。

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
> ntfy 的版本與測試過的不同時，後台只能查看與診斷，不能修改。升級 ntfy 前先以 `tests/contract` 驗證新版本。

## 已知限制

- 不能變更帳號角色。ntfy 的網路 API 不支援，要在 ntfy 主機上以指令處理。
- 不能修改既有 Token 的到期時間，要建立新的 Token 再撤銷舊的。
- 由 ntfy 設定檔維護的項目、適用於所有人的規則與含有 `*` 的規則只能查看。
- 忘記管理員密碼須由維運者在部署主機[停機備份並離線復原](deploy/README.md#忘記管理員密碼)。沒有網路復原入口，初始化檔不能重設密碼。
- 工作階段與登入限流只存在記憶體，後台重新啟動後要重新登入。
- 回復後台不會還原 ntfy 的帳號、規則與 Token。
- 直接 HTTPS 只支援 IPv4，也不適用 rootless Docker。
- 測試只涵蓋 x86-64 Linux 與 Chromium。
