# GitHub

使用 ntfy 內建的 `github` 模板，不需要安裝。模板沒有設定優先度，ntfy 使用預設的 3。

- 網址：`https://ntfy.example.com/cueechoes-test?template=github`
- 範例只涵蓋 issue 事件，標題顯示編號與名稱。
- 必要欄位：`action`、`issue.number`、`issue.title`、`issue.html_url`、`issue.user.html_url`、`repository.html_url`

GitHub 的 Webhook 設定不能加上 `Authorization` 標頭。不要因此開放匿名寫入，也不要把 Token 放進網址。可以改由 GitHub Actions 發送，Token 存在 Actions secrets：

```yaml
on:
  issues:
    types: [opened, closed]
jobs:
  notify:
    runs-on: ubuntu-latest
    steps:
      - env:
          NTFY_TOKEN: ${{ secrets.NTFY_TOKEN }}
        run: |
          curl --fail-with-body -H "Authorization: Bearer $NTFY_TOKEN" -H "Content-Type: application/json" \
            --data-binary @"$GITHUB_EVENT_PATH" "https://ntfy.example.com/cueechoes-test?template=github"
```

執行環境必須連得到 ntfy。這段設定只供參考，沒有在真實的 GitHub 上執行。

留言、pull request 與其他事件不在範例內，會標示為不支援。內建模板支援其中一部分，採用前請自行試送。
