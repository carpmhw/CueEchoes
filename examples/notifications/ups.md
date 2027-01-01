# UPS

範例依資料來源分成兩種 UPS，最後都由 Grafana 發送，格式與 [Grafana](grafana.md) 相同。

| 範例 | 資料來源 | 路徑 |
| --- | --- | --- |
| UPS（NUT） | NUT Exporter | NUT → Alloy → 監控後端 → Grafana → ntfy |
| UPS（SNMP） | SNMP | SNMP → Alloy → 監控後端 → Grafana → ntfy |

網址是 `https://ntfy.example.com/cueechoes-test?template=grafana`。標題寫明 `NUT` 或 `SNMP`，收到通知時才分得出資料來源。

兩種各有「改用電池」與「市電恢復」。只驗證 Grafana 格式的合成事件，沒有連接 UPS，也不會操作設備。`ups-nut-invalid` 缺少 `message`。
