# UPS

兩台 UPS 的資料來源不同，最後都由 Grafana 發送，格式與 [Grafana](grafana.md) 相同。

| 設備 | 資料來源 | 路徑 |
| --- | --- | --- |
| CP650 | NUT Exporter | NUT → Alloy → 監控後端 → Grafana → ntfy |
| CP1500 | SNMP | SNMP → Alloy → 監控後端 → Grafana → ntfy |

網址是 `https://ntfy.example.com/cueechoes-test?template=grafana`。標題寫明 `NUT` 或 `SNMP`，收到通知時才分得出資料來源。

每台各有「改用電池」與「市電恢復」。只驗證 Grafana 格式的合成事件，沒有連接 UPS，也不會操作設備。`ups-nut-invalid` 缺少 `message`。
