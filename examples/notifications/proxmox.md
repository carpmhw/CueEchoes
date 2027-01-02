# Proxmox VE

PVE 有兩種發送方式，選一種即可，不要混用。

| 方式 | 網址 | Body | 優先度 |
| --- | --- | --- | --- |
| 根路徑 JSON | `https://ntfy.example.com/` | [pve-root-body.json](pve-root-body.json) | 固定 4，標籤 `warning` |
| 命名模板 | `https://ntfy.example.com/cueechoes-test?template=ce-proxmox` | [pve-template-body.json](pve-template-body.json) | `error` 5、`warning` 4、其他 3 |

命名模板要先由管理員把 [ce-proxmox.yml](ce-proxmox.yml) 裝到 ntfy 的 `template-dir`。沒有安裝時 ntfy 會拒絕，不會改用其他格式。

## 兩層語法

兩層都使用 `{{ }}`，但由不同的程式處理：

1. **PVE 先展開 Body**：`{{ severity }}`、`{{ escape title }}` 是 PVE 的變數，在送出前換成實際內容。`escape` 會跳脫雙引號、反斜線與換行，少了它 JSON 就可能無效。
2. **ntfy 再套用模板**：`ce-proxmox.yml` 的 `{{ .title }}` 是 ntfy 的 Go 模板，前面有句點，讀取的是收到的 JSON。

使用命名模板時，ntfy 會把內容中的 `\n`（反斜線加 n）換成換行，`C:\temp\new` 這類路徑會被拆成兩行。根路徑 JSON 不受影響，會原樣保留。

在後台測試時請填入已展開的資料。把 PVE 的 Body 原樣貼上，只會看到變數名稱。

## 設定

方法選 `POST`，加上兩個標頭：

- `Content-Type`：`application/json`
- `Authorization`：`Bearer {{ secrets.token }}`，Token 存在 PVE 的秘密欄位 `token`

各種事件的欄位不同，不一定有 `hostname`。要顯示主機名稱時，先查該事件提供的 `fields`。

## 分三步確認

1. **目標測試**：在 PVE 測試通知目標，確認 ntfy 收到。
2. **Matcher**：確認要通知的事件會送到這個目標。
3. **手機**：確認手機真的顯示通知，優先度符合預期。

## Markdown 與圖示

`pve-root-markdown` 是自訂通知的示範，不是 PVE 的 Body。PVE 的 `escape` 只處理 JSON，不會跳脫 Markdown，所以上面兩種 Body 都維持純文字。

只要加上圖示時，在 PVE 的 Webhook 目標多加一個標頭 `X-Icon`，值填自己的圖片網址，適用於命名模板。改用根路徑 JSON 時，則在 Body 加上 `icon` 欄位。是否啟用 Markdown，請先看[動態內容的限制](README.md#markdown-與圖示)。

`pve-error` 含雙引號、反斜線與換行，用來確認跳脫正確。`pve-invalid` 缺少 `message`。
