# Cloudflare

Cloudflare Notifications 的通用 Webhook 不能加上 `Authorization` 標頭，也不能指定 ntfy 主題，因此由 CueEchoes 的 Webhook 轉送代為驗證與發送。這是唯一會經過後台的來源。

**後台、轉送或它使用的 Tunnel 停機時，這個來源的通知會中斷，恢復後也不會補送。** 請在 Cloudflare 另外保留電子郵件通知。要監控的 Tunnel 若正好承載轉送，它中斷時通知也送不出來。

## 三種內容

| 階段 | 送到哪裡 | 內容 |
| --- | --- | --- |
| Cloudflare 送出 | `https://hooks.example.com/v1/webhooks/cloudflare` | [cloudflare-webhook.json](cloudflare-webhook.json)，以 `cf-webhook-auth` 標頭驗證 |
| 純文字模式（預設） | ntfy 根路徑 | `cloudflare-root`：`topic`、`title`、`message`、`priority` |
| 命名模板 | ntfy 的 `/主題?template=ce-cloudflare` | `cloudflare-test`、`cloudflare-alert`：只有 `text` 與 `policy_name` |

兩種模式擇一，由部署設定決定，失敗時不會改用另一種。標題是 `Cloudflare`，有政策名稱時是 `Cloudflare · 政策名稱`，優先度固定 3。

- `text` 必填，空白或不是文字會被拒絕；`cloudflare-invalid` 是缺少 `text` 的反例。
- `policy_name` 選填。`data` 與其他欄位一律不採用，事件不能改變主題、優先度、網址或附件。
- 過長的內容會截斷並加上 `…（已截斷）`，送往 ntfy 的整份 JSON 最多 4096 位元組。這和後台的收件上限（`Relay__MaxBodyBytes`，預設 65536）是兩回事，調低收件上限不會讓內容提早截斷。
- ntfy 的 `message-size-limit` 必須至少 4096（v2.41.0 的預設值）。上限較低時，長通知會被拒絕或變成附件，短通知卻照常成功。低於 4096 或無法確認時不要恢復轉送，核對方式見[訊息上限](../../deploy/cloudflare-relay.md#訊息上限)。

## 命名模板

先由管理員把 [ce-cloudflare.yml](ce-cloudflare.yml) 裝到 ntfy 的 `template-dir`，試送成功並通過[長訊息測試](../../deploy/cloudflare-relay.md#訊息上限)後，才把 `Relay__Cloudflare__Template` 改成 `ce-cloudflare` 並重新部署。在後台儲存草稿不等於安裝；沒有安裝時 ntfy 會拒絕，轉送紀錄會顯示 HTTP 400。

模板使用 `with`，後台顯示「本機無法完整預覽」，請以 ntfy 的實際結果為準。使用模板時，ntfy 會把內容中的 `\n`（反斜線加 n）換成換行；純文字模式會原樣保留。

ntfy 以展開後的長度計算上限。這份模板的本文只有 `{{ .text }}`，最長的事件也放得下。加上固定文字或重複使用 `{{ .text }}` 之後，最長的事件會被拒絕（40041），而且不會改送純文字。模板放進 ntfy 就會生效，因此修改時依序暫停轉送、安裝模板、重做[長訊息測試](../../deploy/cloudflare-relay.md#訊息上限)，再恢復。

## 確認

1. 在後台試送 `cloudflare-alert` 或 `cloudflare-root`，只能確認 ntfy、模板與手機。
2. 啟用轉送並在 Cloudflare 按 Save and Test，才能確認公開網址、Secret 與 Tunnel。
3. 在「Webhook 轉送」以追蹤碼與訊息 ID 對照，再看手機。

Secret 是自己產生的專用值，不要留空，也不要填 ntfy Token。網路、憑證、上線與排查步驟見[Cloudflare Webhook 轉送](../../deploy/cloudflare-relay.md)。

事件內容依 Cloudflare 的公開文件合成，沒有收過真實的 Cloudflare 事件。
