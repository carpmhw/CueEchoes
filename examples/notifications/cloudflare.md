# Cloudflare

Cloudflare Notifications 的通用 Webhook 可以加上自訂標頭，因此和其他服務一樣直接向 ntfy 發送，不經過 CueEchoes。

## 設定

Cloudflare 只會送到可從網際網路連線的位址，而且限 80 或 443 埠。ntfy 只在內網時，要先以 Cloudflare Tunnel 等方式公開。

1. 為 Cloudflare 建立專用的一般帳號（例如 `svc-cloudflare`）與 Token，只給一個主題唯寫權限，步驟見[服務憑證](README.md#服務憑證)。Token 會存在 Cloudflare，不要和其他服務共用。
2. 在 Cloudflare 的 **Alerts → Destinations → Webhooks** 按 **Create**，新增通用 Webhook：
   - **URL**：`https://ntfy.example.com/cueechoes-test`
   - **Secret**：留空。它會以 `cf-webhook-auth` 標頭送出，ntfy 不使用。
   - **自訂標頭**：見下方。
3. ntfy 的網域經過 Cloudflare 代理時，先完成[放行設定](#放行設定)。
4. 按 **Save and Test**，確認手機收到標題是 `Cloudflare` 的通知，再把通知政策改用這個目的地。

請另外保留電子郵件通知。ntfy 或它使用的 Tunnel 中斷時，這裡的通知也送不出來。

### 自訂標頭

逐行新增，冒號前是名稱，後面是值。`Authorization` 必須標為秘密：

```text
Authorization: Bearer $NTFY_TOKEN
X-Template: yes
X-Title: Cloudflare{{ with .policy_name }} - {{ . }}{{ end }}
X-Message: {{ trunc 3900 .text }}
```

把 `$NTFY_TOKEN` 換成實際的 Token，雙大括號原樣填入，由 ntfy 處理。不需要在 ntfy 安裝任何檔案。

- 標題是 `Cloudflare`，有政策名稱時是 `Cloudflare - 政策名稱`。沒有設定優先度，ntfy 使用預設的 3。要改變時加上 `X-Priority`，例如 `4`。
- 本文只取 `text`，其他欄位不採用。
- ntfy 的本文上限是 4096 位元組，超過會整則拒絕（`40041`），因此先截斷成 3900 位元組。截斷處剛好在中文字中間時，最後一個字會變成亂碼。

## 改用命名模板

想把模板放在 ntfy 主機時，由管理員把 [ce-cloudflare.yml](ce-cloudflare.yml) 裝到 `template-dir`，已經裝過舊版時要覆蓋，URL 改成 `https://ntfy.example.com/cueechoes-test?template=ce-cloudflare`，自訂標頭只留 `Authorization`。

優先度固定 3，截斷方式相同。模板使用 `with`，後台顯示「本機無法完整預覽」，請以 ntfy 的實際結果為準。在後台儲存草稿不等於安裝，沒有安裝時 ntfy 會拒絕。

## 放行設定

ntfy 的網域經過 Cloudflare 代理時，Cloudflare 自己的 Webhook 也會受到該網域的防護限制。以下設定只放行這一個路徑，不要關閉整個網域的防護，也不要開放 ntfy 匿名寫入。

**沒有 User-Agent**：Webhook 不帶 `User-Agent`，會被「不允許空白 User-Agent」的自訂規則與預設開啟的 Browser Integrity Check 擋下，而且自訂標頭不能補上它。在 **Security rules** 新增一條自訂規則，排在最前面：

```text
(http.host eq "ntfy.example.com" and http.request.uri.path eq "/cueechoes-test" and http.request.method eq "POST")
```

動作選 **Skip**，勾選 **All remaining custom rules** 與 **Browser Integrity Check**。前者也會略過國家或 IP 限制等其他自訂規則；想保留那些規則時不要勾選，改為在原本的規則排除這個路徑。

**Access**：ntfy 由 Access 保護時，建立專用的 Service Token，在該應用程式新增動作為 **Service Auth** 的政策，只允許這個 Token，再加上兩個自訂標頭：

- `CF-Access-Client-Id`
- `CF-Access-Client-Secret`，必須標為秘密

**Bot Fight Mode**：免費版無法針對單一路徑略過，Skip 規則對它無效。它擋下 Webhook 時，只能關閉，或改用沒有開啟的網域。

## 403 的原因

先到網域的 **Security → Analytics**，開啟 **Events** 頁籤，以測試時間與主機名稱查詢：

| 看到的情況 | 原因 |
| --- | --- |
| 有事件，服務是自訂規則或 Browser Integrity Check | 缺少上面的 Skip 規則，或沒有排在最前面 |
| 有事件，服務是 Bot Fight Mode | Skip 規則無效，見上方說明 |
| 沒有事件，ntfy 由 Access 保護 | Service Token、標頭或政策不符，見下方說明 |
| 沒有事件，ntfy 的回應含 `40301` | 沒有帶 Token，或帳號沒有這個主題的寫入權限。Token 錯誤或過期時是 401 |

Access 的登入紀錄預設隱藏這類驗證，要把 **Service auth logs** 改成 **Show service auth logs**。即使如此，被拒絕的請求也不一定會出現，例如 Client ID 或標頭寫錯時。沒有紀錄不代表 Access 已經放行。

curl 會自動帶上 `User-Agent`，所以 curl 成功不代表 Webhook 能通過。要重現時加上 `-H 'User-Agent:'`。

## 範例與驗證狀態

- `cloudflare-test`：最小的事件，只有 `text`。
- `cloudflare-alert`：完整的告警事件。
- `cloudflare-invalid`：缺少 `text` 的反例。

自訂標頭與命名模板都以隔離的 ntfy 測試，請求不帶 `User-Agent`。事件內容依 Cloudflare 的公開文件合成，放行設定沒有自動測試。

管理員於 2027-01-02 確認，真實的 Cloudflare 可以直接送到 ntfy，手機也收到通知。這次確認不包含上面每一筆範例與每一種放行設定，你的環境仍要以 **Save and Test** 確認。
