# 通知範例

七個來源的合成事件，供後台「通知範例」頁、前端測試與隔離契約測試共用。

除了 Cloudflare，正式服務都直接向 ntfy 發送通知，不經過 CueEchoes，後台停機也不影響。Cloudflare 經由選配的 Webhook 轉送，後台或 Tunnel 停機時會中斷，也不會補送。

| 來源 | 說明 | 有效／反例 |
| --- | --- | --- |
| Proxmox VE | [proxmox.md](proxmox.md) | 5／1 |
| Grafana | [grafana.md](grafana.md) | 3／1 |
| Synology NAS | [synology.md](synology.md) | 2／1 |
| UPS（NUT、SNMP） | [ups.md](ups.md) | 4／1 |
| GitHub | [github.md](github.md) | 2／1 |
| Alertmanager | [alertmanager.md](alertmanager.md) | 2／1 |
| Cloudflare | [cloudflare.md](cloudflare.md) | 3／1 |

## 檔案

- `cases.json`：28 筆事件。後台只載入 `payload`；`expected` 是預期結果，`rejectBeforePublish` 代表這筆是反例，在送出前就要擋下。
- `compatibility.ts`：各格式的必要欄位與檢查規則，頁面與檢查器共用。
- `ce-proxmox.yml`：Proxmox 範例模板，後台的參考模板也使用這個檔案。
- `ce-cloudflare.yml`：Cloudflare 範例模板，後台的參考模板也使用這個檔案。
- `cloudflare-webhook.json`：Cloudflare 送到轉送入口的事件，含有不採用的欄位。
- `pve-root-body.json`、`pve-template-body.json`：填入 PVE 的兩種 Body。
- `evidence.json`：範例版本、實測的 ntfy 版本、日期與資料雜湊。
- `check.ts`：離線檢查，從儲存庫根目錄執行 `node examples/notifications/check.ts`（Node.js 24）。

## 驗證到哪一層

| 層級 | 內容 | 狀態 |
| --- | --- | --- |
| 資料結構 | `check.ts` 核對欄位、預期文字、網域與反例 | 全部 28 筆 |
| 隔離 ntfy | 臨時 ntfy 的實際標題、本文、優先度、標籤、格式與圖示網址 | 21 筆有效範例 |
| 模擬 Webhook | 以服務專用的唯寫 Token 直送正式路徑，由另一個唯讀帳號收件 | 21 筆有效範例 |
| Webhook 轉送 | 模擬 Cloudflare 送到轉送入口，純文字與模板各由唯讀帳號收件 | `cloudflare-webhook.json` 與最小測試 |
| 真實來源 | 實際的 PVE、NAS、UPS、Grafana、GitHub、Alertmanager 與 Cloudflare | 未驗證 |

反例只在送出前攔截，不代表 ntfy 也會拒絕相同內容。修改資料後雜湊不符，`check.ts` 會失敗。先執行下面的契約測試，通過後再更新 `evidence.json`：

```bash
dotnet test tests/contract --filter 'FullyQualifiedName~NotificationExampleTests|FullyQualifiedName~RelayTests'
```

## Markdown 與圖示

`pve-root-markdown` 與 `grafana-root-markdown` 示範自訂通知的格式與圖示。圖示是示意網址，使用前請換成自己的 PNG 或 JPEG；手機要能直接連線，且不需要登入。

以下是 ntfy v2.41.0 的實測結果，由發布回應與訂閱事件核對：

| 發送方式 | Markdown | 圖示 |
| --- | --- | --- |
| 根路徑 JSON | `"markdown": true` | `"icon": "https://cdn.example.com/icon.png"` |
| 命名模板，發送端標頭 | `X-Markdown: true` | `X-Icon: https://cdn.example.com/icon.png` |
| 命名模板的 YAML | 忽略 | 忽略 |
| 送給模板的事件內含同名鍵 | 忽略 | 忽略 |

YAML 和標頭同時設定時，以標頭為準。ntfy 不會對忽略的欄位報錯，所以後台會拒絕把 `markdown`、`icon` 寫進模板草稿，避免誤以為已經生效。標頭只能放 ASCII，含中文的圖示網址請先做百分號編碼；後台試送時會自動處理。

正式服務使用命名模板時，由發送端加上標頭：

```bash
curl -H "Authorization: Bearer $NTFY_TOKEN" -H "Content-Type: application/json" \
  -H "X-Template: ce-proxmox" -H "X-Markdown: true" \
  -H "X-Icon: https://cdn.example.com/icons/proxmox.png" \
  --data-binary @pve-error.json "https://ntfy.example.com/cueechoes-test"
```

**動態內容的限制**：ntfy 不會跳脫事件中的 `*`、`[`、`]` 與反引號。加上 `X-Markdown` 後，主機名稱或錯誤訊息可能改變格式，甚至變成連結。因此專案提供的模板都維持純文字；只有確定內容來源可信時，才在發送端加上這個標頭。只加 `X-Icon` 沒有這個問題。

各平台的呈現不同：

| 平台 | Markdown | 圖示 |
| --- | --- | --- |
| ntfy 網頁版 v2.41.0（隔離實測） | 會排版 | 訊息清單不顯示 |
| Android App | 官方文件列為支援，待驗證 | 官方文件列為支援，待驗證 |
| iPhone、iPad App | 官方文件未列，待驗證 | 官方文件未列，待驗證 |
| 系統通知欄 | 待驗證 | 待驗證 |

官方說明見 ntfy v2.41.0 文件的 Markdown formatting 與 Icons 兩節。

## 服務憑證

每個服務各用一個 ntfy 帳號，只給需要的主題 `write-only`，不要共用後台的測試帳號或管理 Token。

1. 在後台「帳號」建立一般帳號，在「主題與規則」加入該主題的唯寫規則。
2. 在「權限檢查」確認匿名使用者和預設權限都不能寫入這個主題。
3. 建立有期限的 Token，存入該服務的秘密欄位，以 `Authorization: Bearer` 標頭送出。不要寫進網址。Cloudflare 的 Token 改存後台主機的憑證檔，不交給 Cloudflare。
4. 到期前先建立新 Token、更新服務並確認收到通知，再撤銷舊的。

範例中的 `https://ntfy.example.com`、`cueechoes-test` 與 `$NTFY_TOKEN` 都是占位文字。

## 下架範例

從 `cases.json` 刪除有問題的項目並更新雜湊，重新建置後該卡片就會消失。模板草稿、基本測試與 ntfy 的檔案都不受影響。每個來源至少保留兩筆有效範例與一筆反例；整個來源下架時，同步調整 `check.ts` 的來源清單與本頁的表格。
