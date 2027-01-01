# Alertmanager

使用 ntfy 內建的 `alertmanager` 模板，不需要安裝。模板沒有設定優先度，ntfy 使用預設的 3。

- 網址：`https://ntfy.example.com/cueechoes-test?template=alertmanager`
- 必要欄位：`status`（`firing` 或 `resolved`）、`receiver`、至少一則 `alerts`，每則都要有 `labels.alertname`、`annotations` 與 `startsAt`

```yaml
receivers:
  - name: ntfy
    webhook_configs:
      - url: https://ntfy.example.com/cueechoes-test?template=alertmanager
        send_resolved: true
        http_config:
          authorization:
            type: Bearer
            credentials_file: /etc/alertmanager/secrets/ntfy-token
```

標題只取第一則告警的名稱，本文列出全部。告警標題是「🚨 Alert:」，恢復是「✅ Resolved:」。

`alertmanager-invalid` 的 `alerts` 是空陣列，沒有告警可以顯示，會在送出前擋下。
