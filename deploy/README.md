# 部署手冊

新安裝預設直接使用 HTTPS，無須網域或 Nginx。已有部署請看[升級](#升級)或[切換連線方式](#切換連線方式)。[Portainer 部署](portainer/README.md)另有維運指令，不適用本頁的 `data.sh` 和 `recover-admin.sh`。

除另有說明外，指令在 `deploy/` 執行。啟動前依下表選擇入口，`.env` 只保留一行 `COMPOSE_FILE`。

| 連線方式 | `COMPOSE_FILE` | 後台入口 |
|---|---|---|
| [直接 HTTPS](#直接-https)（新安裝預設） | `compose.yaml:compose.https.yaml` | `https://<主機 IP>:8088` |
| [其他主機的 Nginx](#其他主機的-nginx) | `compose.yaml:compose.https.yaml` | HTTPS，另指定受信代理 |
| [同一台主機的 Nginx](#同一台主機的-nginx) | `compose.yaml` | `127.0.0.1:8088` |
| [Nginx 也在容器內](#nginx-也在容器內) | `compose.yaml:compose.proxy-network.yaml` | 共用網路，不發布主機埠 |

## 安裝

需要以 root 執行的 Docker Engine 28 以上與 Compose 2.33.1 以上。發佈的映像只支援 `linux/amd64`，其他平台請[從原始碼建置](#從原始碼建置)。

### 1. 準備設定

從 [Releases](https://github.com/carpmhw/CueEchoes/releases) 選擇支援設定碼的正式版（`v1.1.0` 起）。以下以 `v1.1.0` 為例，部署檔與映像請用同一版本：

```bash
git clone --branch v1.1.0 https://github.com/carpmhw/CueEchoes.git
cd CueEchoes/deploy
cp .env.example .env
docker network ls
```

編輯 [`.env`](.env.example) 既有欄位。以下為直接 HTTPS 範例，請換成實際版本與主機內網 IPv4：

```text
CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:v1.1.0
COMPOSE_FILE=compose.yaml:compose.https.yaml
CUEECHOES_BIND=192.168.1.10
CUEECHOES_ADDRESS=192.168.1.10
CUEECHOES_PORT=8088
NTFY_NETWORK=shared-ntfy
Ntfy__Url=http://ntfy
```

- **同機 ntfy，使用命令列**：填入共用 Docker 網路與容器可達的網址。尚無實例可執行 `docker compose -f compose.ntfy.yaml up -d --wait` 建立[空白實例](compose.ntfy.yaml)，共用網路會自動建立，不必先準備。遷移既有服務須先還原 ntfy 資料。
- **同機 ntfy，使用兩個 Portainer Stack**：改依 [Portainer 指南](portainer/README.md#準備共用網路)先建立獨立的網路，再合併 [ntfy 端設定](portainer/ntfy-network.md)。不要讓它與命令列自動建立的網路同名，否則兩個 ntfy 會接在同一個網路，`http://ntfy` 可能連錯。
- **跨主機 ntfy**：執行 `docker network create cueechoes-ntfy`，填入 `NTFY_NETWORK=cueechoes-ntfy`。`Ntfy__Url` 必須用 HTTPS，避免明文傳送管理 Token。
- 只有直接 HTTPS 與遠端 Nginx 需填 `CUEECHOES_BIND`、`CUEECHOES_ADDRESS`。VPN 與自備憑證見[直接 HTTPS](#直接-https)。

### 2. 準備秘密目錄

即使稍後才放入 Token，也須先建立目錄。外層限本人進入，內層讓容器的 UID 1654 可讀：

```bash
install -d -m 0700 secrets
install -d -m 0755 secrets/cueechoes
```

#### 建立 ntfy 管理 Token

CueEchoes 登入帳號與 ntfy 管理員分開設定。請先啟動已設定 `auth-file` 的 ntfy。在 **ntfy 的部署目錄**執行以下指令；使用 `compose.ntfy.yaml` 時，每次都在 `docker compose` 後加上 `-f compose.ntfy.yaml`。

```bash
docker compose exec ntfy ntfy user list
```

找出標示 `role: admin` 的帳號。若已有管理員，跳過下一行，並把後續的 `cueadmin` 換成實際帳號。只有尚無管理員時，才執行以下指令並依提示設定密碼：

```bash
docker compose exec ntfy ntfy user add --role=admin cueadmin
```

為 CueEchoes 建立專用 Token。它有管理權限，請勿交給通知發送端或手機，也不要截圖或貼到聊天中。

```bash
docker compose exec ntfy ntfy token add --label=cueechoes cueadmin
```

回到 CueEchoes 的 `deploy/`，在 Bash 執行下列指令，只貼上 `tk_` 開頭的 Token，按 Enter。輸入時不會顯示內容：

```bash
(
  read -rsp 'Token：' token || exit 1
  [ -n "$token" ] || exit 1
  printf '%s\n' "$token" > secrets/cueechoes/ntfy-token || exit 1
  chmod 0644 secrets/cueechoes/ntfy-token
)
```

### 3. 啟動

自動化部署若要[以密碼檔建立管理員](#以密碼檔建立管理員)，請先準備檔案。

```bash
docker compose config --quiet
docker compose pull
docker compose up -d --no-build --wait
docker compose ps
```

直接 HTTPS 預設只發布指定 IPv4 的 `8088` 到容器 `8443`。`healthy` 只表示後台與本機資料庫可用。拉取遭拒時先核對映像名稱、標籤與 GHCR 權限。

### 4. 建立管理員

啟動後立即在可信的部署主機取得憑證指紋與一次性設定碼：

```bash
docker compose logs cueechoes | grep -E '指紋|設定碼'
```

1. 開啟 `https://<主機 IP>:8088`。使用自簽憑證時，瀏覽器會警告憑證不受信任。
2. 比對瀏覽器顯示的 SHA-256 指紋與日誌最後一筆。若不一致或無法核對，請停止操作；確認一致後才接受警告。
3. 輸入日誌最後一筆設定碼，並設定至少 12 個字元的管理員密碼。完成後會直接登入，請把密碼存至密碼管理器。

設定碼限用一次，重啟即更換。使用 Nginx 時，先完成代理設定，從代理的 HTTPS 網址操作。建立管理員前請限制入口與日誌存取。

> [!WARNING]
> 已經使用過的後台不應該再要求建立管理員。出現時代表掛載到錯誤或空白的資料，請先執行 `docker compose stop`，核對專案名稱與資料卷，不要繼續設定。

登入後重新整理總覽，開啟「帳號」確認 ntfy 資料可讀。若出現 `Ntfy:TokenFile`，檢查 `CUEECHOES_SECRETS_DIR`（預設 `./secrets/cueechoes`）是否唯讀掛載到 `/run/secrets`，以及 `ntfy-token` 是否可讀且只含一枚 Token。修正掛載須重建容器；補放或更新檔案不必重啟。

### 以密碼檔建立管理員

自動化部署可以改用密碼檔，不必開啟瀏覽器。`v1.0.0` 不支援設定碼，也要使用這個方式。在第一次啟動前建立：

```bash
openssl rand -base64 24 > secrets/cueechoes/admin-password
chmod 0644 secrets/cueechoes/admin-password
```

有密碼檔時不會產生設定碼，內容不合規則會拒絕啟動。把密碼另存至密碼管理器，看到日誌出現「管理員已建立」後執行 `rm secrets/cueechoes/admin-password`。

## 連線方式

### 直接 HTTPS

沿用[安裝](#安裝)的設定，瀏覽器直連時不要設定 `CUEECHOES_TRUSTED_PROXY`。`CUEECHOES_BIND` 是主機監聽的 IPv4；`CUEECHOES_ADDRESS` 是寫入自簽憑證的 IP 或英文名稱，多個以逗號分隔。

- 憑證保存在金鑰卷，升級或重建容器後不變，效期 825 天。
- 變更 `CUEECHOES_ADDRESS`，或在到期前 30 天內重新啟動，會產生新的憑證並再次出現警告。只在啟動時檢查，連續執行超過效期時要自行重新啟動。

**使用自己的憑證**：把憑證（含中繼憑證）與未加密的私鑰存成 `secrets/cueechoes/tls.crt` 與 `tls.key`，權限 `0644`，並在 `.env` 加入：

```text
CUEECHOES_TLS_CERTIFICATE=/run/secrets/tls.crt
CUEECHOES_TLS_KEY=/run/secrets/tls.key
```

憑證無法使用時後台會拒絕啟動，不會改用自簽憑證。

**限制來源**：預設只接受內網位址，其他來源會收到 403。可以用 `CUEECHOES_ALLOWED_SOURCES` 縮小或加入 VPN 網段：

```text
CUEECHOES_ALLOWED_SOURCES=192.168.1.0/24,100.64.0.0/10
```

直接 HTTPS 的 Compose 在未設定或留空時套用 `private`。若要保留全部內網並加入 VPN，填 `private,100.64.0.0/10`。項目前後可留空白，空項目或多餘逗號會導致啟動失敗。直接設定後端 `Access:AllowedSources` 時，留空則不限制來源。

> [!IMPORTANT]
> - Docker 發布的埠不受 `ufw` 的一般規則限制。需要以防火牆阻擋時，依 [Docker 的說明](https://docs.docker.com/engine/network/packet-filtering-firewalls/)設定 `DOCKER-USER`。
> - 不要綁定 IPv6 位址，也不要使用 rootless Docker。兩者可能讓所有連線看起來都來自內網，來源限制與登入限流會失效。
> - 從這台主機本身連線時，來源可能顯示為容器閘道。縮小來源範圍後仍要在本機使用時，加入 `172.31.88.1/32`。

### Nginx 日誌與套用方式

兩份範例的存取日誌都省略查詢參數與來源頁。原生錯誤行無法遮罩，因此兩個 `server` 都將 `error_log` 導向 `/dev/null`，會失去站台連線與 TLS 錯誤細節。遇到 502 時，依存取日誌的 `upstream` 狀態檢查後台、位址及受信憑證。

備份原設定，套用範例的 `log_format` 與兩個 `server` 的日誌設定，保留自己的網域、憑證與來源限制。執行 `nginx -t` 通過後再 `nginx -s reload`。用假條件查詢及下載操作紀錄，確認代理、容器與收集器均未記錄查詢參數、來源頁或回應內容。

### 其他主機的 Nginx

先完成[直接 HTTPS](#直接-https) 的設定，再於 `.env` 加入 Nginx 主機的 IP：

```text
CUEECHOES_TRUSTED_PROXY=192.168.1.2/32
```

使用自簽憑證時，啟動後匯出公開憑證，複製到 Nginx 主機的 `/etc/nginx/certs/`：

```bash
docker compose exec -T cueechoes cat /keys/https/cueechoes.crt > cueechoes.crt
```

以 [nginx/cueechoes-remote.conf](nginx/cueechoes-remote.conf) 為範本，改成自己的網域、憑證與後台位址。

- 自簽憑證重新產生後，Nginx 會回應 502，要重新匯出並重新載入 Nginx。
- 後台使用自備憑證時，`proxy_ssl_trusted_certificate` 改成簽發者的憑證，`proxy_ssl_name` 改成憑證內的名稱。
- 內網的其他裝置仍可直接連到後台。要強制經過 Nginx 時，以防火牆只允許 Nginx 主機。

### 同一台主機的 Nginx

將 `.env` 的選檔改為 `COMPOSE_FILE=compose.yaml`，移除 `CUEECHOES_TRUSTED_PROXY`，沿用容器閘道的信任設定。以 [nginx/cueechoes.conf](nginx/cueechoes.conf) 為範本，改成自己的網域與憑證。

後台只接受 Nginx 轉送的 HTTPS 請求。出現「後台只能經由 HTTPS 使用」時，檢查 Nginx 是否送出 `X-Forwarded-Proto`，以及來源是否符合 `CUEECHOES_TRUSTED_PROXY`。

### Nginx 也在容器內

把 Nginx 加入共用的內部網路並指定固定位址。將 `.env` 的選檔改為 `COMPOSE_FILE=compose.yaml:compose.proxy-network.yaml`，填入 `PROXY_NETWORK` 與 `CUEECHOES_TRUSTED_PROXY`（只填 Nginx 的固定位址加 `/32`）。後台不發布主機埠，Nginx 改連 `http://cueechoes:8080`。

### 切換連線方式

1. 先完成升級，確認原入口可登入。[備份](#備份)資料，保存原 `.env` 及代理設定。
2. 依[模式表](#部署手冊)替換 `COMPOSE_FILE`，移除舊模式的代理與網路設定，填妥新模式欄位。確認 shell 沒有同名變數覆蓋 `.env`。
3. 使用備份保留的本機映像，避免 `latest` 已改指其他版本。將 `backup` 換成本次備份目錄，在 Bash 執行：

   ```bash
   backup=~/cueechoes-backup-$(date +%F)
   image=$(cat "$backup/image") &&
     id=$(cat "$backup/image-id") &&
     [ -n "$id" ] && [ "$(docker image inspect -f '{{.Id}}' "$image")" = "$id" ] &&
     docker compose config --quiet &&
     CUEECHOES_IMAGE="$image" docker compose up -d --no-build --pull never --wait
   ```

   若檢查失敗，請先核對備份目錄與本機映像。成功後用 `docker compose ps` 核對發布位址與埠，再核對憑證並用原帳號登入。上述映像指定只對這次啟動生效，日後執行 `up` 前請確認 `.env` 的映像版本。
4. 若切換失敗，還原原 `.env` 與代理設定，重做第 3 步。保留資料卷與金鑰卷，不要執行 `down -v`。若憑證已更新，請重新核對指紋及遠端代理信任。

### 安全界線

- 使用同一台主機的 Nginx 時，能在這台主機上執行程式的人可以直接連到 `127.0.0.1:8088` 並冒充 Nginx，略過來源限制與登入限流，但仍需要管理員密碼。主機上有不受信任的使用者時，請改用直接 HTTPS 或容器內的 Nginx。

### 監控

預設關閉。讓 [Grafana Alloy](monitoring/cueechoes.alloy) 加入後台容器網路，在 `.env` 設定 `Metrics__Listen=0.0.0.0:9464` 和 `Metrics__AllowedSources__0=172.31.88.3/32`（換成收集端實際的固定內網位址）。**禁止將監控埠發布到主機或交給代理轉送。**

## 開放修改功能

在 `.env` 逐項開啟 `Writes__*`，例如 `Writes__CreateUser=true`。`Writes__ReadOnly=true` 會暫停 ntfy 寫入與測試通知，本機主題、Token 備註與模板草稿仍可編輯。修改設定後執行 `docker compose up -d --no-build --wait`。

測試通知預設關閉。可選下列兩種來源，管理 Token 只用來管理資源。

**後台設定**：確認 `Ntfy__Url`、管理 Token、資料卷與持久化金鑰環（映像內 `/keys`）可用。設定 `Writes__ReadOnly=false`、`Writes__SendTest=true`、`Writes__CreateToken=true`。需要自動建立帳號才開 `Writes__CreateUser=true`，需要補精確規則才開 `Writes__SetAccess=true`。另行撤銷才需 `Writes__RevokeToken=true`。由部署者套用一次，精靈不會更改容器環境。

在「測試通知」選兩個不同的一般帳號，核對發送唯寫、接收唯讀與匿名權限，預覽差異後確認。每次選一個主題發送驗證，全部通過再啟用。只用合成資料，手機顯示另行確認。部署清單非空時限制本機範圍；空時只允許精靈保存的主題。換發後確認舊憑證用途，再至帳號頁獨立撤銷。中斷先以追蹤碼核對，勿重複建立。取消、停用或切回檔案不清理上游資源。

**模板測試**：在 Compose 的 `.env` 或 Portainer Stack 的後台環境變數設定 `Writes__ReadOnly=false`、`Writes__SendTest=true`、`TestNotifications__AllowTemplates=true`，重建後台容器。此開關預設關閉，獨立於自訂通知。只在 ntfy 安裝自訂 `.yml`（預設 `/etc/ntfy/templates`），不要掛入後台。v2.41.0 支援 `github`、`grafana`、`alertmanager`；同名檔案會覆蓋內建輸出。後台登錄名稱無法確認檔案存在。試送時可選填 Markdown 與圖示，只以標頭送出，不需修改 `.yml`；ntfy 會忽略寫在 `.yml` 內的這兩項設定。請用合成資料在核准主題試送，確認後會真的通知訂閱者。回復時設 `TestNotifications__AllowTemplates=false` 並重建，保留目錄與稽核，重新檢查基本及自訂通知。

#### 安裝通知模板

在「通知模板」編輯的草稿不會自動送到 ntfy。後台不需要也不應掛載 ntfy 的設定目錄或 Docker socket，請由管理員安裝：

1. 在「通知模板」匯出檔案。檔名就是模板名稱，例如 `ce-proxmox.yml`。
2. 在 ntfy 的部署目錄把檔案放進 `template-dir`（預設 `/etc/ntfy/templates`）對應的主機目錄。已有同名檔案時先備份，例如 `cp -p templates/ce-proxmox.yml templates/ce-proxmox.yml.bak`。檔案須讓 ntfy 的執行身分可讀。v2.41.0 每次發送都會重新讀取檔案，不必重啟。
3. 在「測試通知」的「自訂模板設定」登錄相同名稱，回到「通知模板」按「記錄已安裝修訂 N」，再以合成資料試送。

**還原**：在後台回復草稿不會還原 ntfy 的檔案。先由管理員把備份的 `.yml` 放回 `template-dir`，再到「測試通知」試送確認。在「通知模板」把草稿回復到相同內容後，再記錄一次已安裝的修訂。

**停用編輯**：設定 `NotificationTemplates__Enabled=false` 並重建後台容器，會隱藏入口並拒絕修改。草稿、修訂與匯出都保留，可直接開啟 `/templates` 查看；測試通知不受影響。改回 `true` 即可繼續編輯。

#### 接上正式服務

各服務直接向 ntfy 發送，不使用後台的管理 Token 或測試帳號，後台停機也不影響。欄位與設定見[通知範例](../examples/notifications/README.md)。

1. 在「帳號」為這個服務建立一般帳號，只對需要的主題設定唯寫規則。
2. 在「權限檢查」分別查詢匿名與這個帳號，確認匿名和預設權限不能寫入該主題。
3. 建立有期限的 Token，存入服務的秘密欄位，以 `Authorization: Bearer` 標頭和 `Content-Type: application/json` 送出。**不要放進網址**，網址會留在代理與服務的日誌。
4. 從服務發送一次測試，確認 ntfy 已接受、手機也有顯示。

| ntfy 的回應 | 處理方式 |
|---|---|
| 401 | Token 無效或已到期，重新建立並更新服務 |
| 403 | 沒有寫入權限，核對帳號的規則與主題名稱 |
| 400，錯誤碼 40024、40042 | 內容不是有效的 JSON。檢查雙引號與換行有沒有跳脫，PVE 的 Body 要使用 `escape` |
| 400，錯誤碼 40041；413 | 通知或請求內容過大，縮短後再送 |
| 400，錯誤碼 40047 | 找不到模板，確認 `template-dir` 有同名的 `.yml` |
| 400，錯誤碼 40043、40044、40048 | 模板語法或函式不支援，檢查上游檔案 |
| 400，錯誤碼 40045 | 模板執行失敗，核對必要欄位與資料型別 |
| 429 | 請求太頻繁，稍後再試或減少通知 |

結果和預期不同時，先確認 ntfy 有沒有同名檔案覆蓋內建模板。要停止某個服務，撤銷它的 Token 即可，其他服務與後台測試不受影響。

**自訂通知**：檔案與本機模式都預設關閉自訂。需要時在 Compose 的環境檔或 Portainer Stack 同時設定 `Writes__ReadOnly=false`、`Writes__SendTest=true`、`TestNotifications__AllowCustom=true` 並重建後台容器。確認使用契約支援的 ntfy 版本及預設訊息大小限制（4096 位元組）；若上游限制更小，請保持關閉。預覽只讀本機；實送會通知訂閱者。標題最多 256 位元組、標籤最多 8 個各 32 位元組，完整 UTF-8 JSON 含本文、格式、圖示網址與跳脫字元最多 4096 位元組。Markdown 與圖示沿用同一個開關，不需另外設定。設回 `TestNotifications__AllowCustom=false` 並重新套用即可關閉，基本測試與歷史紀錄保留。

**檔案模式**：舊部署有指定主題且從未切換時沿用原檔，更新檔案無須重啟。啟用 `Writes__SendTest` 前，在 ntfy 的部署目錄建立兩個一般帳號。將 `example-test` 換成專用測試主題：

```bash
docker compose exec ntfy ntfy user add cueechoes-sender
docker compose exec ntfy ntfy user add cueechoes-receiver
docker compose exec ntfy ntfy access cueechoes-sender example-test write-only
docker compose exec ntfy ntfy access cueechoes-receiver example-test read-only
docker compose exec ntfy ntfy token add --label=cueechoes-test cueechoes-sender
docker compose exec ntfy ntfy token add --label=cueechoes-test cueechoes-receiver
```

兩枚 Token 分別存成 `secrets/cueechoes/test-publisher-token` 與 `test-subscriber-token`，權限 `0644`，並在 `.env` 填入 `TestNotifications__Topics__0`。

## 更換憑證

| 憑證 | 步驟 |
|---|---|
| ntfy 管理 Token | 建立新的 Token，覆寫 `ntfy-token`，在總覽確認正常後，以 `ntfy token remove <管理員帳號> <舊 Token>` 撤銷舊的。不必重新啟動 |
| 測試 Token | 覆寫對應的檔案，發送一次測試後撤銷舊的。不必重新啟動 |
| 正式服務的 Token | 先建立新的並更新服務，確認收到通知後再撤銷舊的。在「Token」頁可查 30 天內到期的項目 |
| Nginx 的 TLS 憑證 | 更新 Nginx 的憑證並重新載入，與後台無關 |
| 後台的自備憑證 | **先**取代 `tls.key`，**再**取代 `tls.crt`，約 10 秒後核對瀏覽器顯示的是新憑證。不必重新啟動，但切換時新連線可能短暫中斷；順序相反時可能繼續使用舊憑證，重新啟動即可 |
| 後台的自簽憑證 | 自動更新。懷疑私鑰外洩時執行 `docker compose exec cueechoes rm -r /keys/https`，再執行 `docker compose restart` |
| 管理員密碼 | 在「設定」輸入現用密碼、新密碼及確認。成功後所有裝置均須重新登入。忘記密碼時依下節復原 |
| Data Protection 金鑰 | 自動輪替。懷疑外洩時停止後台、清空金鑰卷再啟動，自簽憑證也會重新產生 |

總覽的「後台憑證檔」只讀公開憑證，剛換檔時連線可能仍使用舊憑證。只在 Nginx 終止 TLS 時顯示「由代理提供」。經代理連線請另查 Nginx 對外憑證的到期日：`openssl x509 -noout -enddate -in <憑證檔>`。

## 忘記管理員密碼

密碼檔與設定碼無法重設既有帳號。請由有本機 Docker 與資料卷權限的維運者，使用已完成資料庫升級的版本，在互動終端依序執行。腳本依停止容器的 `Database__Path` 選取 `/data` 內的資料庫，**不可執行 `down` 或刪除資料卷**。

```bash
./data.sh backup ~/cueechoes-before-reset-$(date +%Y%m%d-%H%M%S) --keep-stopped
./recover-admin.sh
# 確認顯示重設成功並記下追蹤碼後才啟動
docker compose up -d --no-build --wait cueechoes
```

備份須使用新目錄。兩次輸入相同的單行新密碼（至少 12 字元，須與原密碼不同，前後空白會保留）。輸入不回顯，按 Esc 取消。不要透過參數、環境變數、檔案或管線提供密碼。復原容器沒有網路，只掛載後台資料卷。重啟後以新密碼登入，核對操作紀錄、主題用途與憑證；原工作階段已失效，ntfy 收發與帳號權限不受影響。

命令失敗時先檢查服務是否停止、資料卷權限、磁碟空間及映像與資料庫版本。若中斷或結果不明，保留備份，依追蹤碼核對操作紀錄及登入結果，勿直接重送。必要時用 `./data.sh restore <備份目錄>` 回復相符映像和資料。**還原會帶回備份時的密碼與稽核紀錄**，請先限制入口，確認或重新更換密碼後再開放。

## 備份

使用後台綁定時，資料庫含受保護的收發憑證。資料庫和金鑰環合在一起即可還原機密，請限制備份存取並分離保管。還原後先保持 `Writes__ReadOnly=true`，核對 ntfy 位址、帳號、主題與 Token 的遮罩及效期。已在上游撤銷的 Token 不會復活。遺失金鑰或變更主機時保留稽核，重新綁定；不會自動改用檔案。回復前先停用發送，核對舊檔有效後明確切回檔案模式。

```bash
./data.sh backup ~/cueechoes-backup-$(date +%F)
```

請指定新目錄。腳本暫停後台，完成後恢復原本執行中的服務；加 `--keep-stopped` 可在備份成功後保持停機。通知收發不受影響。

| 檔案 | 內容 |
|---|---|
| `data.tar` | 管理員帳號、操作紀錄、主題目錄（含帳號註記）、Token 備註 |
| `keys.tar` | Data Protection 金鑰、自簽憑證與私鑰 |
| `env` | 當時的 `.env` |
| `image`、`image-id` | 本機備份標籤 `cueechoes:backup-*` 與 Docker 映像 ID |
| `SHA256SUMS` | 內容檢查碼 |

- `secrets/cueechoes/` 內的密碼檔、ntfy Token、自備 TLS 憑證與私鑰不在備份內，請另外保管。後台產生的自簽憑證與私鑰已包含在 `keys.tar`。
- 限制備份存取權。在備份目錄執行 `ls -l` 和 `sha256sum -c SHA256SUMS` 核對日期與內容。
- 備份不含映像本體。跨主機回復前，以 `docker save` 保存 `image` 所列標籤，再於目標主機用 `docker load` 載入。
- 刪除舊備份時，一併以 `docker image rm` 刪除對應的標籤。
- ntfy 的資料要另外備份。

## 升級

**保留原 `.env` 與連線方式。** 未指定 `COMPOSE_FILE` 的舊部署仍使用同機 Nginx。先檢查來源清單，移除空項目並確認管理員位址在允許範圍內。

記下目前版本，選定目標正式版（以下以 `v1.1.0` 為例）。先取得標籤，再停機備份；每步成功才繼續：

```bash
git fetch --tags
./data.sh backup ~/cueechoes-before-upgrade --keep-stopped
git checkout v1.1.0
```

在 `.env` 將 `CUEECHOES_IMAGE` 改為[相同版本](#固定版本)。使用 `latest` 時，部署檔須對應最新正式版，`main` 可能較新。自行建置請改用[原始碼建置指令](#從原始碼建置)取代 `pull`。

```bash
docker compose config --quiet
docker compose pull
docker compose up -d --no-build --wait
```

確認可以登入、總覽的「後台版本」與部署檔的版本相同，而且操作紀錄還在。

新增通知格式與圖示的版本會在操作紀錄加入兩個可留空的欄位，升級時自動處理，既有紀錄不變。下載的 CSV 在最後多出 `markdown` 與 `hasIcon` 兩欄，JSON 也有同名欄位。

### 從 v1.5.0 移除 Webhook 轉送

`v1.5.0` 的 Cloudflare Webhook 轉送已經移除，改由 Cloudflare 直接向 ntfy 發送。沒有啟用過轉送時略過這一節，照一般步驟升級。

1. 依 [Cloudflare 的說明](../examples/notifications/cloudflare.md)新增直送的目的地，按 **Save and Test** 確認手機收到，再把通知政策改過去。
   - ntfy 必須能從網際網路連線。目前只在內網時，先決定如何公開，再開始升級。
   - 可以沿用 `svc-cloudflare` 帳號與主題，但要建立新的 Token，不要拿轉送用的那一枚。
   - 使用 `ce-cloudflare` 模板時，先以新版檔案覆蓋 ntfy 主機上的舊檔。舊檔不會截斷，過長的通知會被 ntfy 拒絕，而 **Save and Test** 的短訊息測不出來。
2. 在「Webhook 轉送」按「暫停轉送」，再到 Cloudflare 刪除舊的目的地與轉送用的 Published application。
3. **取得新版部署檔之前**，先從 `.env` 的 `COMPOSE_FILE` 移除 `:compose.relay.yaml`，並刪除 `HOOKS_NETWORK` 與 `Relay__*`，再執行 `docker compose up -d --no-build --wait`。漏掉選檔時，Compose 與備份腳本會因為找不到 `compose.relay.yaml` 而停止，資料不受影響，改好後重新執行即可。
4. 依[升級](#升級)的步驟備份並更新。升級時會刪除轉送的暫停狀態與投遞紀錄，只有升級前的備份還有；操作紀錄會保留。
5. 確認正常後清理。先撤銷轉送使用的 Token（依原手冊建立時，標籤是 `cueechoes-relay`），保留直送的那一枚。讓 cloudflared 離開轉送網路後再執行，網路用過其他名稱時自行替換：

```bash
rm secrets/cueechoes/relay_cloudflare secrets/cueechoes/relay_ntfy_token
docker network rm cueechoes_hooks
```

要退回 `v1.5.0` 時，從升級前的備份[回復](#升級失敗時回復)，不要只改映像標籤。Cloudflare 直送不受影響。

### 固定版本

在 `.env` 指定正式版標籤，例如：

```text
CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:v1.1.0
```

正式映像的「後台版本」顯示 `vX.Y.Z`，即使用 `latest` 拉取也一樣。`main` 映像顯示提交前七碼，例如 `1a2b3c4` 對應 `sha-1a2b3c4`。

請使用標籤，不要使用 `@sha256:` 開頭的 digest，否則[回復](#升級失敗時回復)時無法恢復映像名稱。舊版可能無法讀取新版的資料，要退回舊版時請從備份回復，不要只改標籤。

### 從原始碼建置

把 `.env` 的 `CUEECHOES_IMAGE` 改成 `cueechoes:local`，安裝與升級時以下列指令取代 `docker compose pull`：

```bash
CUEECHOES_VERSION=$(git describe --tags --always --dirty) docker compose build
```

總覽顯示建置時的 `CUEECHOES_VERSION`，留空時顯示「無法辨識」。上例使用 Git 標籤、距標籤的提交數與短代號，無可用標籤時只顯示短代號；`-dirty` 表示已追蹤檔案有未提交的修改。

### 升級 ntfy

後台只在 ntfy 與[測試過的版本](../README.md#版本)相同時開放修改與測試通知。兩邊可依任意順序升級，版本不同的期間仍可正常收發通知，兩邊都更新後自動恢復。

ntfy 自行管理時，依原本的方式備份並改用相同版本的映像。使用 `compose.ntfy.yaml` 時，先取得新版部署檔，再於 `deploy/` 執行。重啟期間會短暫無法收發：

```bash
umask 077
docker compose -f compose.ntfy.yaml pull
docker compose -f compose.ntfy.yaml stop
docker compose -f compose.ntfy.yaml run --rm -T --no-deps --entrypoint tar ntfy -C /var/lib/ntfy -cf - . > ~/ntfy-before-upgrade.tar
tar -tf ~/ntfy-before-upgrade.tar   # 必須列出 user.db 才繼續
docker compose -f compose.ntfy.yaml up -d --wait
```

備份含明文 Token，請限制存取。完成後在總覽確認版本與「可以使用的操作」。v2.39.0 的資料升級到 v2.41.0 後，帳號、規則、Token 與訊息都會保留；改回 v2.39.0 的映像也能繼續使用同一份資料。

## 升級失敗時回復

先限制入口，依備份的 `env` 將 `.env` 改回原版本、連線與寫入設定，並切回升級前的部署檔。腳本不會還原 `.env`。

```bash
git checkout v1.0.0      # 換成升級前的版本
./data.sh restore ~/cueechoes-before-upgrade
```

腳本核對備份與本機映像，將目前資料存入 `replaced-*`，再還原舊映像、資料與金鑰。**管理員密碼也會回到備份時的狀態。** 啟動時暫停 ntfy 寫入，核對前請勿修改本機資料。

1. 登入，查看總覽、帳號與操作紀錄。
2. 比對 ntfy 的差異。備份之後做過的帳號、規則與 Token 變更仍在 ntfy，但不在回復後的操作紀錄中。回復前的資料在腳本列出的 `replaced-*` 目錄。
3. 執行腳本列出的 `docker tag` 與 `docker compose up`，恢復原本的映像名稱與修改設定。不要把 `CUEECHOES_IMAGE` 改成 `cueechoes:backup-*`，下次建置會覆寫這份備份的映像。

執行第 3 步之前，其他 `docker compose up` 會換回升級失敗的映像，也會解除唯讀。

使用 `latest` 時，第 3 步只把這台主機的 `latest` 改回舊版。修正版發佈前不要執行 `docker compose pull`，否則會再次取得升級失敗的版本；也可以改為[固定版本](#固定版本)，使用前一版的標籤。

`replaced-*` 也是完整的備份。回復錯了可以再執行 `./data.sh restore <replaced-* 目錄>` 找回。回復中途失敗時，排除原因後重新執行相同的指令。

## 停用

```bash
docker compose down        # 保留資料與金鑰
```

要一併刪除資料與金鑰時加上 `-v`。兩者都不影響 ntfy。最後記得撤銷後台使用的 Token。
