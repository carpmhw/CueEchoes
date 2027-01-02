# Cloudflare Webhook 轉送

選配功能，預設關閉。Cloudflare Notifications 不能直接呼叫 ntfy：它不能加上 `Authorization` 標頭，也不能指定主題。轉送在後台的同一個容器另開 8081 埠，驗證 Cloudflare 的 Secret 後，以專用的唯寫 Token 送到一個固定的私人主題。

```text
Cloudflare Notifications
  → https://hooks.example.com/v1/webhooks/cloudflare    驗證 cf-webhook-auth
  → Cloudflare Tunnel → http://cueechoes:8081           cueechoes_hooks 網路
  → ntfy 的 cloudflare 主題 → 手機                       專用唯寫 Token
```

> [!IMPORTANT]
> 後台、Tunnel 或 ntfy 停機時，這個來源的通知會中斷，恢復後也不會補送。請在相同的 Cloudflare 通知政策保留電子郵件目的地。監控的 Tunnel 若正好承載轉送，它中斷時通知也送不出來。

映像須包含「Webhook 轉送」頁面。舊版映像會忽略 `Relay__` 設定，不會開啟 8081。本頁的 Compose、指南與映像請使用同一版本。

## 1. 先確認入口

這個網址可以從網際網路連線，主要的驗證是 Secret。Tunnel 不會驗證呼叫者，Cloudflare 的來源 IP 也由許多服務共用，不能代替驗證。開始前在 Cloudflare 核對：

| 檢查 | 可以繼續 | 先停下來 |
|---|---|---|
| Access 應用程式 | 沒有涵蓋 `hooks.example.com` | `*.example.com` 之類的萬用應用程式涵蓋它，或規定所有入口都要經過 Access |
| WAF、Bot 與速率規則 | 不會封鎖或要求驗證這個 POST | 會出現封鎖、JavaScript 驗證或 Managed Challenge |
| 重新導向與 Worker 路由 | 沒有套用到這個主機 | 會改變網址、方法或內容 |
| 快取規則 | 沒有套用到這個主機，或設定為略過 | 強制快取所有內容 |
| 主機名稱 | 全新的名稱，只給轉送使用 | 已經指向後台、ntfy 或其他服務 |

**不要為了通過測試而把整個網域設為 Bypass、放寬原有的 Access，或開放 ntfy 匿名寫入。**

必須全程經過 Access 時，不要使用本頁的直接連線。改以公開的 Worker 接收：由它檢查方法、大小與 Cloudflare 的 Secret，重新建立請求，再以 Service Token 的兩個 Access 標頭與另一組轉送 Secret 連到受保護的主機。Access 只允許那一個 Service Token，Worker 不跟隨重新導向，也不持有 ntfy Token。本專案沒有提供或測試這個 Worker，需要另外評估。

## 2. 建立 ntfy 帳號

在 ntfy 容器內執行（使用終端機時在前面加上 `docker compose exec ntfy`，Portainer 可開啟容器的 **Console**），密碼使用隨機值。`cloudflare` 是主題，改用其他名稱時要一併設定 `Relay__Cloudflare__Topic`。

```bash
ntfy user add svc-cloudflare
ntfy access svc-cloudflare cloudflare write-only
ntfy token add --label=cueechoes-relay svc-cloudflare
```

也可以從後台的「帳號」完成。手機使用另一個帳號，對 `cloudflare` 只給 `read-only`。

在「權限檢查」核對：`svc-cloudflare` 只能寫入 `cloudflare`，不能讀取，也不能寫入其他主題；匿名使用者兩者都不行。不要使用後台的管理 Token 或測試帳號，轉送會拒絕啟用。

## 3. 建立網路

```bash
docker network create --driver bridge --internal cueechoes_hooks
```

這個網路不屬於任何 Stack，只讓 cloudflared 與後台加入，不要用 ntfy 的網路代替。移除或重建任何一個 Stack，網路都會保留。

在 **cloudflared 的部署**保留原有網路，另外加入這一個。internal 網路不能對外，少了原有網路，Tunnel 就連不上 Cloudflare：

```yaml
services:
  cloudflared:
    networks:
      default: {}
      hooks: {}

networks:
  hooks:
    external: true
    name: cueechoes_hooks
```

- Docker 的 bridge 網路沒有埠級隔離。cloudflared 也碰得到後台的其他埠，因此來源限制、登入與防偽驗證仍然必要，也不要把 Tunnel 指到 8443 或 8080。
- 8081 不發布到主機，只提供 HTTP，只適合同一台受信任的主機。cloudflared 在其他主機時，把它移到後台的主機，或在前方架設 TLS 代理並由 cloudflared 驗證憑證，不要關閉憑證驗證，也不要直接發布 8081。

## 4. 準備憑證

產生轉送專用的 Secret，並存入上一步的 Token。兩份都掛載在 `/run/secrets`，容器只能讀取。

**一般部署**，在 `deploy/` 執行：

```bash
(
  openssl rand -base64 32 | tr '+/' '-_' | tr -d '=\n' > secrets/cueechoes/relay_cloudflare || exit 1
  read -rsp 'svc-cloudflare 的 Token：' token || exit 1
  [ -n "$token" ] || exit 1
  printf '%s\n' "$token" > secrets/cueechoes/relay_ntfy_token || exit 1
  chmod 0644 secrets/cueechoes/relay_cloudflare secrets/cueechoes/relay_ntfy_token
)
```

**Portainer**，在主機執行：

```bash
(
  openssl rand -base64 32 | tr '+/' '-_' | tr -d '=\n' | sudo install -o 1654 -g 1654 -m 0600 /dev/stdin /srv/cueechoes/secrets/relay_cloudflare || exit 1
  read -rsp 'svc-cloudflare 的 Token：' token || exit 1
  [ -n "$token" ] || exit 1
  printf '%s\n' "$token" | sudo install -o 1654 -g 1654 -m 0600 /dev/stdin /srv/cueechoes/secrets/relay_ntfy_token
)
```

Secret 只交給 Cloudflare，Token 只留在這台主機。不要放進網址、環境變數、Git、截圖或工單。

## 5. 啟用

| 部署方式 | 做法 |
|---|---|
| 一般部署 | 在 `.env` 的 `COMPOSE_FILE` 結尾加上 `:compose.relay.yaml`，例如 `COMPOSE_FILE=compose.yaml:compose.https.yaml:compose.relay.yaml`，再執行 `docker compose up -d --no-build --wait` |
| Portainer | 以 [`portainer/compose.relay.yaml`](portainer/compose.relay.yaml) 取代 Stack 的內容，環境變數不變，再按 **Update the stack** |

網路用了其他名稱時，加入 `HOOKS_NETWORK`。其他設定都有預設值，寫在 `.env` 或 Stack 的環境變數：

| 設定 | 預設 | 說明 |
|---|---|---|
| `Relay__Enabled` | `true`（選用上述檔案時） | 後台本身的預設是 `false`。設為 `false` 時不監聽，也不讀取憑證 |
| `Relay__Port` | `8081` | 不能與後台、監控相同 |
| `Relay__Cloudflare__Topic` | `cloudflare` | 唯一的目的地，事件不能改變它 |
| `Relay__Cloudflare__Template` | 空白 | 空白是純文字。填 `ce-cloudflare` 前要先[安裝模板](README.md#安裝通知模板)並試送，缺少時 ntfy 會拒絕，不會改用純文字 |
| `Relay__Cloudflare__SecretFile` | `/run/secrets/relay_cloudflare` | 至少 32 個隨機位元組的 Base64URL 值 |
| `Relay__Cloudflare__PublisherTokenFile` | `/run/secrets/relay_ntfy_token` | `svc-cloudflare` 的 Token |
| `Relay__MaxBodyBytes` | `65536` | 收到的內容上限 |
| `Relay__TimeoutSeconds` | `5` | 等候 ntfy 的時間 |
| `Relay__SourcePerMinute` | `60` | 通過驗證的請求上限 |
| `Relay__GlobalPerMinute` | `120` | 所有請求的上限，包含驗證失敗 |
| `Relay__MaxConcurrent` | `4` | 同時處理的上限，不排隊 |

設定或憑證有誤時只停用轉送，後台照常運作。到「Webhook 轉送」查看原因：

| 畫面 | 意義 |
|---|---|
| 部署沒有開啟轉送 | 沒有選用轉送的 Compose，或 `Relay__Enabled=false` |
| 轉送沒有啟動 | 設定、憑證或埠有誤，依畫面修正後重新部署 |
| 目前不能轉送 | 執行中憑證失效，或 `Writes__ReadOnly=true`。補回憑證檔後不必重啟 |
| 已暫停 | 首次啟用、手動暫停、曾以唯讀方式啟動或還原備份。按「恢復轉送」才會送出 |
| 轉送中 | 通過驗證的事件會送到 ntfy |

測試通知的開關不影響轉送。`Writes__ReadOnly=true` 啟動過一次就會改回暫停，解除唯讀後仍要按「恢復轉送」。一般重新啟動會沿用原本的狀態。

## 6. 隔離測試

**通過之前不要建立公開路由。** 先在「Webhook 轉送」按「恢復轉送」，再從 `cueechoes_hooks` 網路測試。這會送出一則真的通知：

```bash
secret=/srv/cueechoes/secrets/relay_cloudflare   # 一般部署改成 "$PWD/secrets/cueechoes/relay_cloudflare"
image=$(docker inspect -f '{{.Config.Image}}' cueechoes-cueechoes-1)
docker run --rm -i --user 0 --network cueechoes_hooks -v "$secret:/secret:ro" --entrypoint sh "$image" <<'SH'
probe() {
  echo "$1：$(wget -Y off -S -T 10 -O /dev/null --header 'Content-Type: application/json' --header "cf-webhook-auth: $2" \
    --post-data '{"text":"Hello World!"}' "http://cueechoes:8081$3" 2>&1 | grep -oE 'HTTP/1.1 [0-9]+|bad address|refused' | head -n 1)"
}
probe '沒有 Secret' '' /v1/webhooks/cloudflare
probe '正確的 Secret' "$(cat /secret)" /v1/webhooks/cloudflare
probe '管理路徑' "$(cat /secret)" /api/session
SH
```

| 測試 | 應該得到 |
|---|---|
| 沒有 Secret | `HTTP/1.1 403` |
| 正確的 Secret | `HTTP/1.1 200`；503 代表還沒恢復或憑證無法使用 |
| 管理路徑 | `HTTP/1.1 404` |

確認手機收到標題為 `Cloudflare` 的 `Hello World!`，而且「投遞紀錄」多一筆「ntfy 已接受」。

## 7. 建立公開路由

以下會公開入口，需要有權限變更 Cloudflare 設定的人同意。

1. 在既有的 Tunnel 新增一個獨立的 **Published application**：

   | 欄位 | 內容 |
   |---|---|
   | Hostname | `hooks.example.com` |
   | Path | `^/v1/webhooks/cloudflare$`，以正規表示式比對。轉送本身也會拒絕其他路徑 |
   | Service | `http://cueechoes:8081` |

2. 確認其他路徑落在 Tunnel 的 404，不會轉到後台、ntfy 或其他服務。
3. 確認沒有更動原有網域的 Access、路由與 Bypass。
4. 從外部網路測試沒有 Secret 的請求，應該得到 403，而且「入口拒絕」的 403 增加一次：

   ```bash
   curl -sS -o /dev/null -w '%{http_code}\n' -H 'Content-Type: application/json' -d '{"text":"Hello World!"}' https://hooks.example.com/v1/webhooks/cloudflare
   ```

   得到 403 但次數沒有增加，代表是 Access 或 WAF 擋下的，請看[排查](#排查)。

## 8. 設定 Cloudflare

到 **Alerts → Destinations → Webhooks → Create**：

| 欄位 | 內容 |
|---|---|
| Name | `CueEchoes Cloudflare` |
| URL | `https://hooks.example.com/v1/webhooks/cloudflare`，不加查詢參數 |
| Secret | `relay_cloudflare` 檔案的內容。不要留空，也不要填 ntfy Token |

按 **Save and Test**，逐項填寫下表。**前一項成功不代表後一項也成功**，沒有做的項目請標為待驗：

| 項目 | 從哪裡看 | 結果 |
|---|---|---|
| Cloudflare 顯示的結果與時間（UTC） | Cloudflare 畫面 | 待驗 |
| 實際的 `Content-Type` | 結果為 415 時，由 Cloudflare 或代理的紀錄取得 | 待驗 |
| 追蹤碼與投遞結果 | 「Webhook 轉送」的投遞紀錄 | 待驗 |
| ntfy 訊息 ID 與主題 | 投遞紀錄，與訂閱端比對 | 待驗 |
| 手機收到、標題與本文可讀 | 手機 | 待驗 |

全部確認後，先把目的地加到一個測試用的通知政策，同時保留電子郵件。觀察成功與拒絕次數，再加到正式的政策。不要為了測試而中斷正式的 Tunnel。

## HTTP 狀態對照

| 轉送的回應 | 意義 | 後台的紀錄 |
|---|---|---|
| 200 | ntfy 已接受，不代表手機已顯示 | 追蹤碼、訊息 ID |
| 400、413、415 | 內容格式、大小或媒體類型不符 | 只有次數 |
| 403 | Secret 不符 | 只有次數 |
| 404、405 | 路徑或方法不符 | 只有次數 |
| 429 | 超過流量，附上 `Retry-After` | 只有次數 |
| 502 | ntfy 拒絕、連不上，或回應無法判斷 | 追蹤碼，以及「ntfy 拒絕」或「結果未知」 |
| 503 | 暫停、唯讀，憑證或資料庫無法使用 | 只有次數 |
| 504 | 等候 ntfy 逾時 | 追蹤碼、「結果未知」 |

「結果未知」的訊息可能已經送達。依時間到 ntfy 的主題核對，後台不會重送；Cloudflare 可能自行重試，因此同一件事也可能收到兩次。

次數在重新啟動後歸零。已有結果的投遞紀錄保留 14 天，最多 10,000 筆，需要核對的會一直保留。紀錄不含通知內容與憑證。

## 排查

先記下 Save and Test 的時間，再依序核對。能取得 Ray ID 時，用它在 Cloudflare 搜尋。

| 觀察 | 下一步 |
|---|---|
| 得到 403，「入口拒絕」沒有增加 | 請求沒有到達轉送。檢查目的地的主機、涵蓋它的 Access 應用程式、WAF 的 Security Events 與 Tunnel 路由。Access 沒有紀錄不代表已放行。不要先改 ntfy 的規則 |
| 得到 403，「入口拒絕」的 403 增加 | Secret 不符。核對是否留空、多了空白或換行、輪替只改了一邊，或代理重複加上標頭。不要把值印到日誌 |
| 得到 502，投遞紀錄是「ntfy 拒絕（HTTP 401 或 403）」 | 401 是 Token 無效或到期；403 是 `svc-cloudflare` 對主題沒有寫入權限，核對主題拼字與規則 |
| 得到 502，投遞紀錄沒有增加 | cloudflared 連不到 8081。核對兩個容器都在 `cueechoes_hooks`、服務是 `http://cueechoes:8081`，以及「Webhook 轉送」顯示的部署狀態 |
| 得到 200，手機沒有通知 | 以訊息 ID 在 ntfy 核對，再檢查手機訂閱的伺服器與主題、讀取權限，以及系統的通知設定 |

沒有投遞紀錄，也沒有增加次數時，只能說後台沒有看到它，不能斷定 Cloudflare 沒有送出。

ntfy 回應的 JSON 含有 `40301` 時是 ntfy 的權限問題，代表網址直接指到 ntfy，沒有經過轉送。

## 輪替憑證

輪替期間 Cloudflare 的通知會中斷，先確認電子郵件目的地有效。

**Secret**：Cloudflare 的既有目的地只能改名或刪除，要建立新的。

1. 在「Webhook 轉送」按「暫停轉送」。
2. 重新產生 `relay_cloudflare`（只執行[步驟 4](#4-準備憑證) 的 `openssl` 那一行）。不必重新啟動，舊值立即失效。
3. 按「恢復轉送」，重做[隔離測試](#6-隔離測試)，確認新值得到 200。
4. 在 Cloudflare 以新的 Secret 建立目的地，按 Save and Test。
5. 把通知政策改到新的目的地，再刪除舊的。從舊的目的地測試應該得到 403。

**ntfy Token**：先按「暫停轉送」，為 `svc-cloudflare` 建立新的 Token 並覆寫 `relay_ntfy_token`，恢復後重做隔離測試。成功後在 ntfy 執行 `ntfy token remove svc-cloudflare <舊 Token>`。

## 停用與回復

依序操作，任何一步之後都可以停下來：

1. 在「Webhook 轉送」按「暫停轉送」。
2. 在 Cloudflare 把通知政策改回電子郵件或其他備援，再刪除這個 Webhook 目的地。
3. 刪除 Tunnel 新增的 Published application。原有的路由與 Access 不要動。
4. 一般部署從 `COMPOSE_FILE` 移除 `:compose.relay.yaml`，Portainer 改回 [`portainer/compose.yaml`](portainer/compose.yaml)，重新部署。
5. 撤銷 `svc-cloudflare` 的 Token，刪除 `relay_cloudflare` 與 `relay_ntfy_token`。
6. 確認 cloudflared 也離開 `cueechoes_hooks` 後，才刪除這個網路。ntfy 的共用網路繼續保留。

投遞紀錄留在後台的資料庫，再次啟用時仍可查看。

**還原備份**：還原後以唯讀方式啟動，轉送會改回暫停，即使備份當時正在轉送。解除唯讀、核對主題與憑證後，再按「恢復轉送」。兩份憑證檔不在備份內，請另外保管。

**退回舊版**：不要只改映像版本。先完成上面的停用步驟，再依部署方式從升級前的備份還原（[一般部署](README.md#升級失敗時回復)、[Portainer](portainer/README.md#升級與回退)）。升級後的資料，包含投遞紀錄，會存在備份目錄的 `replaced-*`。
