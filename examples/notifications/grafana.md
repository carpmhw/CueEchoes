# Grafana

使用 ntfy 內建的 `grafana` 模板，不需要安裝。模板沒有設定優先度，ntfy 使用預設的 3。

- 網址：`https://ntfy.example.com/cueechoes-test?template=grafana`
- Contact point 類型選 Webhook，Authorization Header 的 Scheme 填 `Bearer`，Credentials 填服務專用的 Token。
- 必要欄位：`status`（`firing` 或 `resolved`）、`title`、`message`。Grafana 的 Webhook 預設就會提供。

告警標題前會加上 🚨，恢復時是 ✅。

- **告警群組**：同一組告警合併成一則，標題與本文會包含整組內容。群組有變化，或到了重送間隔時會再送。想逐則通知時，在 Grafana 調整分組。
- **空訊息**：`message` 空白時，本文會變成 ntfy 的預設文字 `triggered`。請檢查 Grafana 的訊息模板。
- **長訊息**：內建模板只保留前 2000 位元組，中文約 666 字，結尾可能是不完整的字。

## Markdown 與圖示

`grafana-root-markdown` 是自訂通知的示範，Grafana 的 Webhook 不會送出這種格式。正式告警繼續使用內建模板，內容維持純文字。

ntfy 只從標頭 `X-Markdown`、`X-Icon` 讀取格式與圖示。Contact point 能自訂標頭時才可使用，請先確認你的 Grafana 版本。告警內容來自標籤與註解，啟用 Markdown 前請先看[動態內容的限制](README.md#markdown-與圖示)。

`grafana-invalid` 缺少 `message`。ntfy 有同名的 `grafana.yml` 時會覆蓋內建輸出，實際結果會和這裡的預期不同。
