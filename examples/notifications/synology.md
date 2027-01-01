# Synology DS723+

NAS 不直接呼叫 ntfy。既有的監控系統收集溫度，由 Grafana 判斷後發送，因此格式與 [Grafana](grafana.md) 相同。改由 Alertmanager 發送時，使用 [Alertmanager](alertmanager.md) 的格式。

- 資料來源：DS723+ 的溫度指標
- Webhook 發送者：Grafana
- 網址：`https://ntfy.example.com/cueechoes-test?template=grafana`

範例文字是合成資料，沒有建議的溫度門檻。請依設備文件與實際環境在 Grafana 設定。

只驗證 Grafana 格式的合成事件，沒有連接 NAS 或監控系統。`nas-invalid` 缺少 `message`。
